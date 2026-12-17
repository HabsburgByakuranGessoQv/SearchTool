//! Strict read-only framed transfer receiver, compatible with protocol 153.
//! A returned receipt is the only permission to consume provisional bytes.
use super::{require,field,Result,package_entry::{Digest,hex},result_export::cancelled};
use base64::{engine::general_purpose::STANDARD,Engine};
use serde::{Deserialize,Deserializer,de::{self,Visitor,MapAccess,SeqAccess}};
use serde_json::{Value,Map,json};
use std::{fmt,io::{Read,Write},sync::atomic::AtomicBool};
const MAX_FRAME:usize=1024*1024;
const MAX_CHUNK:usize=65536;
pub(super) const LIMIT:u64=1024*1024*1024;

// serde_json::Value normally accepts duplicate names using last-wins.
// Reject them at every nesting level, before applying wire contracts.
struct Strict(Value);
impl<'de> Deserialize<'de> for Strict{
    fn deserialize<D:Deserializer<'de>>(d:D)->std::result::Result<Self,D::Error>{
        struct V;
        impl<'de> Visitor<'de> for V{
            type Value=Strict;
            fn expecting(&self,f:&mut fmt::Formatter<'_>)->fmt::Result{f.write_str("unique-field JSON")}
            fn visit_bool<E:de::Error>(self,v:bool)->std::result::Result<Strict,E>{Ok(Strict(Value::Bool(v)))}
            fn visit_i64<E:de::Error>(self,v:i64)->std::result::Result<Strict,E>{Ok(Strict(v.into()))}
            fn visit_u64<E:de::Error>(self,v:u64)->std::result::Result<Strict,E>{Ok(Strict(v.into()))}
            fn visit_f64<E:de::Error>(self,v:f64)->std::result::Result<Strict,E>{Ok(Strict(v.into()))}
            fn visit_str<E:de::Error>(self,v:&str)->std::result::Result<Strict,E>{Ok(Strict(v.into()))}
            fn visit_string<E:de::Error>(self,v:String)->std::result::Result<Strict,E>{Ok(Strict(v.into()))}
            fn visit_unit<E:de::Error>(self)->std::result::Result<Strict,E>{Ok(Strict(Value::Null))}
            fn visit_none<E:de::Error>(self)->std::result::Result<Strict,E>{Ok(Strict(Value::Null))}
            fn visit_seq<A:SeqAccess<'de>>(self,mut a:A)->std::result::Result<Strict,A::Error>{
                let mut values=Vec::new();
                while let Some(Strict(v))=a.next_element()?{values.push(v);}
                Ok(Strict(Value::Array(values)))
            }
            fn visit_map<A:MapAccess<'de>>(self,mut a:A)->std::result::Result<Strict,A::Error>{
                let mut map=Map::new();
                while let Some((name,Strict(value)))=a.next_entry::<String,Strict>()?{
                    if map.insert(name,value).is_some(){return Err(de::Error::custom("duplicate JSON field"));}
                }
                Ok(Strict(Value::Object(map)))
            }
        }
        d.deserialize_any(V)
    }
}
pub(super) fn parse(bytes:&[u8])->Result<Value>{Ok(serde_json::from_slice::<Strict>(bytes)?.0)}
pub(super) fn exact(value:&Value,keys:&[&str])->bool{
    value.as_object().is_some_and(|o|o.len()==keys.len()&&keys.iter().all(|k|o.contains_key(*k)))
}
pub(super) fn receive(input:&mut impl Read,id:&str,output:&mut impl Write,maximum:u64,cancel:&AtomicBool)->Result<Value>{
    receive_with_message(input,id,output,maximum,cancel,"后台证据交接未完成：")
}
pub(super) fn receive_examples(input: &mut impl Read, id: &str, output: &mut impl Write, maximum: u64) -> Result<Value> {
    // Wait for the Host's receipt or cancellation reply before releasing the owning window.
    receive_with_message(input, id, output, maximum, &AtomicBool::new(false), "")
}
fn receive_with_message(input:&mut impl Read,id:&str,output:&mut impl Write,maximum:u64,cancel:&AtomicBool,error_prefix:&str)->Result<Value>{
    require(maximum<=LIMIT&&!id.is_empty(),"文件交接预算无效")?;
    let mut offset=0u64;let mut hash=Digest::new()?;
    let mut frame=Vec::new();
    loop{
        cancelled(cancel)?;
        let mut header=[0;4];input.read_exact(&mut header)?;
        let size=u32::from_le_bytes(header) as usize;
        require((1..=MAX_FRAME).contains(&size),"文件交接帧长度无效")?;
        frame.resize(size,0);input.read_exact(&mut frame)?;
        cancelled(cancel)?;
        let reply=parse(&frame)?;
        let fields=reply.as_object().ok_or("文件交接响应无效")?;
        require(["requestId","ok","payload"].iter().all(|k|fields.contains_key(*k))&&fields.keys().all(|k|
            matches!(k.as_str(),"requestId"|"ok"|"payload"|"errorCode"|"error"|"waitingForReadBudget"|"readingProgress")),
            "文件交接响应字段无效")?;
        require(reply["requestId"]==id&&reply["ok"].is_boolean(),"文件交接响应身份无效")?;
        let flag=|key:&str|->Result<bool>{
            match reply.get(key){None=>Ok(false),Some(v)=>v.as_bool().ok_or_else(||"文件交接进度标记无效".into())}
        };
        let wait=flag("waitingForReadBudget")?;let progress=flag("readingProgress")?;
        if wait||progress{
            require(reply["ok"]==true&&!(wait&&progress)&&reply["payload"].is_null()&&reply["error"].is_null()&&reply["errorCode"].is_null(),
                "文件交接进度响应无效")?;continue;
        }
        if reply["ok"]!=true{
            return Err(format!("{error_prefix}{}",reply["error"].as_str().unwrap_or("未知错误")).into());
        }
        require(reply["error"].is_null()&&reply["errorCode"].is_null(),"文件交接成功响应无效")?;
        let payload=&reply["payload"];
        require(payload["offset"].as_u64()==Some(offset),"文件交接位置不连续")?;
        if exact(payload,&["offset","data"]){
            let text=field(payload,"data")?;
            require(!text.is_empty()&&text.len()<=MAX_CHUNK.div_ceil(3)*4,"文件交接块过长")?;
            let bytes=STANDARD.decode(text)?;
            require(!bytes.is_empty()&&bytes.len()<=MAX_CHUNK&&bytes.len() as u64<=maximum-offset,"文件交接超过预算")?;
            output.write_all(&bytes)?;hash.update(&bytes)?;offset+=bytes.len() as u64;
        }else if exact(payload,&["offset","receipt"]){
            let receipt=&payload["receipt"];
            require(exact(receipt,&["length","sha256"])&&receipt["length"].as_u64()==Some(offset),"文件交接最终长度无效")?;
            let expected=field(receipt,"sha256")?;
            let digest=hash.finish()?;
            require(hex(expected)&&digest.eq_ignore_ascii_case(expected),"文件交接摘要不一致")?;
            cancelled(cancel)?;
            return Ok(json!({"length":offset,"sha256":digest}));
        }else{return Err("文件交接帧字段无效".into());}
    }
}

#[cfg(test)]
pub(super) mod tests{
    use super::*;
    use std::io::Cursor;
    use std::sync::atomic::Ordering;
    use crate::package_entry::sha256;
    pub fn frame(output:&mut Vec<u8>,reply:&Value){
        let bytes=serde_json::to_vec(reply).unwrap();
        output.extend_from_slice(&(bytes.len() as u32).to_le_bytes());output.extend_from_slice(&bytes);
    }
    pub fn wire(bytes:&[u8],id:&str)->Vec<u8>{
        let mut output=Vec::new();let mut offset=0;
        frame(&mut output,&json!({"requestId":id,"ok":true,"payload":null,"waitingForReadBudget":true}));
        for chunk in bytes.chunks(65536){
            frame(&mut output,&json!({"requestId":id,"ok":true,"payload":{"offset":offset,"data":STANDARD.encode(chunk)}}));offset+=chunk.len();
        }
        frame(&mut output,&json!({"requestId":id,"ok":true,"payload":null,"readingProgress":true}));
        frame(&mut output,&json!({"requestId":id,"ok":true,"payload":{"offset":offset,"receipt":{"length":offset,"sha256":sha256(bytes,offset as u64).unwrap()}}}));
        output
    }
    #[test]fn framed_stream_requires_full_receipt_and_bounds(){
        let bytes=(0..=255).cycle().take(131089).collect::<Vec<u8>>();
        let cancel=AtomicBool::new(false);let mut output=Vec::new();
        let source=wire(&bytes,"x");
        let receipt=receive(&mut Cursor::new(&source),"x",&mut output,bytes.len() as u64,&cancel).unwrap();
        assert_eq!(output,bytes);assert_eq!(receipt["length"],131089);
        for (name,stream,id,budget) in [
            ("truncated",source[..source.len()-1].to_vec(),"x",LIMIT),
            ("wrong request",source.clone(),"y",LIMIT),
            ("budget",source.clone(),"x",65536),
            ("zero frame",vec![0;4],"x",LIMIT),
        ]{
            assert!(receive(&mut Cursor::new(stream),id,&mut Vec::new(),budget,&cancel).is_err(),"{name}");
        }
        let mut bad=Vec::new();
        frame(&mut bad,&json!({"requestId":"x","ok":true,"payload":{"offset":1,"data":"YQ=="}}));
        assert!(receive(&mut Cursor::new(bad),"x",&mut Vec::new(),LIMIT,&cancel).is_err());
        let mut bad=Vec::new();
        frame(&mut bad,&json!({"requestId":"x","ok":true,"payload":{"offset":0,"receipt":{"length":0,"sha256":"0".repeat(64)}}}));
        assert!(receive(&mut Cursor::new(bad),"x",&mut Vec::new(),LIMIT,&cancel).is_err());
        cancel.store(true,Ordering::Release);
        assert!(receive(&mut Cursor::new(source),"x",&mut Vec::new(),LIMIT,&cancel).is_err());
    }
    #[test]fn duplicate_and_ambiguous_fields_are_rejected(){
        for text in [r#"{"x":1,"x":2}"#,r#"{"x":{"y":1,"y":2}}"#,r#"[{"x":1,"x":2}]"#]{
            assert!(parse(text.as_bytes()).is_err());
        }
        let cancel=AtomicBool::new(false);
        for reply in [
            json!({"requestId":"x","ok":true,"payload":null,"waitingForReadBudget":true,"readingProgress":true}),
            json!({"requestId":"x","ok":true,"payload":{"offset":0,"data":"YQ==","receipt":null}}),
            json!({"requestId":"x","ok":true,"payload":{"offset":0,"data":""}}),
            json!({"requestId":"x","ok":false,"payload":false,"error":"source changed"}),
        ]{
            let mut bytes=Vec::new();frame(&mut bytes,&reply);
            assert!(receive(&mut Cursor::new(bytes),"x",&mut Vec::new(),LIMIT,&cancel).is_err());
        }
    }
}
