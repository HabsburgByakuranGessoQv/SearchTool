use super::{field, package_entry::{hex, Digest}, report_transfer, require, Peer, Result};
use base64::{engine::general_purpose::STANDARD, Engine};
use serde_json::{json, Value};
use super::owned_client::cancellable_pipe::Channel;
use std::{fs::File, io::{self, Read, Write}, sync::atomic::{AtomicBool, Ordering}, thread};

const FRAME_LIMIT: usize = 1024 * 1024;
const CHUNK: usize = 65536;

pub(super) fn send(peer: &mut Peer, operation: &str, input: &mut File, length: u64, stop: &AtomicBool, submitted:&mut Option<String>) -> Result<Value> {
    send_file(peer, operation, input, length, stop, submitted, None)
}

pub(super) fn send_file(peer: &mut Peer, operation: &str, input: &mut File, length: u64, stop: &AtomicBool,
    submitted: &mut Option<String>, snapshot: Option<&Value>) -> Result<Value> {
    let mut header = json!({"operationId":operation,"length":length});
    let command = if let Some(import) = snapshot {
        header["import"] = import.clone();
        if import.is_null() { "bodyIndexSnapshotInspect" } else { "bodyIndexSnapshotImport" }
    } else { "portableImport" };
    peer.framed_upload(command, header, |file,id,request| {
        let writer_failed = AtomicBool::new(false);
        let mut read = Channel::new(file, stop, Some(&writer_failed), "工作区导入")?;
        let mut write = Channel::new(file, stop, None, "工作区导入")?;
        frame(&mut write,request)?;
        let ready = response(&mut read,id)?;
        require(report_transfer::exact(&ready,&["operationId","ready"]) && ready["operationId"]==operation && ready["ready"]==true,
            "工作区导入准备身份不一致")?;

        // Host progress and failures can arrive while a full pipe is accepting data.
        let (reply, uploaded, send_failed_first) = thread::scope(|scope| {
            let writer_failed = &writer_failed;
            let writer = scope.spawn(move || {
                let result = upload(&mut write,input,operation,length,submitted,snapshot.is_none()).map_err(|error|error.to_string());
                if result.is_err() { writer_failed.store(true,Ordering::Release); }
                result
            });
            let reply = response(&mut read,id);
            let send_failed_first = writer_failed.load(Ordering::Acquire);
            if reply.is_err() { read.interrupt(); }
            (reply,writer.join().map_err(|_|"工作区上传线程异常终止"),send_failed_first)
        });
        let reply = match reply {
            Ok(reply) => reply,
            Err(error) if error.is::<Rejected>() => return Err(error),
            Err(error) if send_failed_first => {
                let send_error = uploaded.ok().and_then(|result|result.err()).unwrap_or_default();
                return Err(format!("{error}；工作区发送端：{send_error}").into());
            },
            Err(error) => return Err(error),
        };
        let digest = uploaded.map_err(io::Error::other)?.map_err(io::Error::other)?;
        let transfer = &reply["transfer"];
        let actual_hash = field(transfer,"sha256")?;
        require(report_transfer::exact(transfer,&["length","sha256"]) &&
            transfer["length"].as_u64()==Some(length) && hex(actual_hash) && actual_hash.eq_ignore_ascii_case(&digest),
            "工作区上传完整字节摘要不一致")?;
        if let Some(import) = snapshot {
            require(report_transfer::exact(&reply,&["operationId","summary","operation","transfer"]) &&
                reply["operationId"] == operation && reply["operation"].is_null() == import.is_null() &&
                reply["summary"]["bytes"] == transfer["length"] && reply["summary"]["sha256"] == digest &&
                (import.is_null() || import["snapshotSha256"] == digest), "索引快照交接身份或摘要不一致")?;
            Ok(reply)
        } else {
            require(report_transfer::exact(&reply,&["saved","transfer"]), "工作区上传响应字段不一致")?;
            Ok(reply["saved"].clone())
        }
    })
}

// PortableWorkspaceArchive hashes the magic and every framed record except the final
// seal. The upload receipt separately authenticates every byte, including the seal.
// Keep at most one split length prefix. The Host validates the JSON and seal itself.
struct ArchiveHash {
    hash: Digest,
    remaining: u64,
    payload: usize,
    prefix: [u8;4],
    filled: usize,
    seal: bool,
}

impl ArchiveHash {
    fn new(length:u64)->Result<Self> {
        Ok(Self { hash:Digest::new()?, remaining:length, payload:b"FileSearchWorkspace\n1\n".len(),
            prefix:[0;4], filled:0, seal:false })
    }

    fn update(&mut self, mut bytes:&[u8])->Result<()> {
        while !bytes.is_empty() {
            if self.payload!=0 {
                let n=self.payload.min(bytes.len());
                if !self.seal { self.hash.update(&bytes[..n])?; }
                self.payload-=n;
                self.remaining=self.remaining.checked_sub(n as u64).ok_or("会话文件长度不符")?;
                bytes=&bytes[n..];
                continue;
            }
            let n=(4-self.filled).min(bytes.len());
            self.prefix[self.filled..self.filled+n].copy_from_slice(&bytes[..n]);
            self.filled+=n;
            bytes=&bytes[n..];
            if self.filled==4 {
                self.remaining=self.remaining.checked_sub(4).ok_or("会话记录头截断")?;
                self.payload=u32::from_le_bytes(self.prefix) as usize;
                require((1..=4*1024*1024).contains(&self.payload) && self.payload as u64<=self.remaining,
                    "会话记录长度无效")?;
                self.seal=self.payload as u64==self.remaining;
                if !self.seal { self.hash.update(&self.prefix)?; }
                self.filled=0;
            }
        }
        Ok(())
    }

    fn finish(self)->Result<String> {
        require(self.seal && self.remaining==0 && self.filled==0 && self.payload==0,"会话结束记录缺失或截断")?;
        self.hash.finish()
    }
}

#[cfg(test)]
pub(super) fn test_archive(bytes:&[u8],id:&str)->Result<(String,String)> {
    let mut submitted=None;
    let full=upload(&mut std::io::sink(),&mut &bytes[..],id,bytes.len() as u64,&mut submitted,true)?;
    Ok((full,submitted.ok_or("missing seal")?))
}

fn upload(output: &mut impl Write, source: &mut impl Read, operation: &str, length: u64,
    submitted:&mut Option<String>, archive:bool) -> Result<String> {
    let mut seal=archive.then(||ArchiveHash::new(length)).transpose()?;
    let mut hash = Digest::new()?;
    let mut buffer = vec![0;CHUNK];
    let mut offset = 0;
    while offset < length {
        let bytes = &mut buffer[..(length-offset).min(CHUNK as u64) as usize];
        source.read_exact(bytes)?;
        hash.update(bytes)?;
        if let Some(seal)=seal.as_mut() { seal.update(bytes)?; }
        frame(output,&serde_json::to_vec(&json!({"operationId":operation,"offset":offset,"data":STANDARD.encode(&*bytes)}))?)?;
        offset += bytes.len() as u64;
    }
    require(source.read(&mut [0;1])? == 0, "工作区源文件长度已变化")?;
    let digest = hash.finish()?;
    // Until the final frame, no valid import can have been accepted.
    *submitted=Some(match seal {Some(hash)=>hash.finish()?,None=>digest.clone()});
    frame(output,&serde_json::to_vec(&json!({"operationId":operation,"offset":offset,"receipt":{"length":offset,"sha256":digest}}))?)?;
    Ok(digest)
}

fn frame(output: &mut impl Write, bytes: &[u8]) -> Result<()> {
    require((1..=FRAME_LIMIT).contains(&bytes.len()),"工作区导入帧大小无效")?;
    output.write_all(&(bytes.len() as u32).to_le_bytes())?;
    output.write_all(bytes)?;
    Ok(())
}

#[derive(Debug)]
pub(super) struct Rejected(String);
impl std::fmt::Display for Rejected {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(formatter,"后台拒绝导入：{}",self.0)
    }
}
impl std::error::Error for Rejected {}

fn response(input: &mut impl Read, id: &str) -> Result<Value> {
    let mut bytes = Vec::new();
    loop {
        let mut header = [0;4];
        input.read_exact(&mut header)?;
        let length = u32::from_le_bytes(header) as usize;
        require((1..=FRAME_LIMIT).contains(&length),"工作区导入响应过大或为空")?;
        bytes.resize(length,0);
        input.read_exact(&mut bytes)?;
        let reply = report_transfer::parse(&bytes)?;
        let object = reply.as_object().ok_or("工作区导入响应无效")?;
        require(reply["requestId"]==id && reply["ok"].is_boolean() && object.contains_key("payload") && object.keys().all(|key|
            matches!(key.as_str(),"requestId"|"ok"|"payload"|"waitingForReadBudget"|"readingProgress"|"error"|"errorCode")),"工作区导入回执身份或字段无效")?;
        let flag = |key| match reply.get(key) {
            None => Ok(false), Some(value) => value.as_bool().ok_or("工作区导入进度标记无效"),
        };
        let wait = flag("waitingForReadBudget")?;
        let progress = flag("readingProgress")?;
        if reply["ok"]==false {
            require(!wait && !progress && reply["payload"]==false && reply["errorCode"].as_str().is_some_and(|code|!code.is_empty()), "工作区导入失败回执无效")?;
            return Err(Rejected(field(&reply,"error")?.into()).into());
        }
        require(reply["error"].is_null() && reply["errorCode"].is_null(), "工作区导入成功回执无效")?;
        if !wait && !progress { return Ok(reply["payload"].clone()); }
        require(!(wait&&progress) && reply["payload"].is_null(),"工作区导入进度回执无效")?;
    }
}

#[cfg(test)]
#[test]
fn archive_seal_and_upload_hash_have_different_byte_ranges() {
    // One length-prefixed record followed by a seal. Only the upload includes the seal.
    let bytes=b"FileSearchWorkspace\n1\n\x03\0\0\0abc\x04\0\0\0seal";
    let seal="5F52A91ADF7DA40185D794006031627A621427DFF171FA48F862F97881F36BF7";
    let full="8CE167C9E247391066F4E157205A0A49083E0DA82FC0F7BCF032690D46AB4382";
    for size in [1,3,23,64,bytes.len()] {
        let mut hash=ArchiveHash::new(bytes.len() as u64).unwrap();
        for chunk in bytes.chunks(size) {hash.update(chunk).unwrap();}
        assert_eq!(hash.finish().unwrap(),seal);
    }
    for archive in [true,false] {
        let mut submitted=None;
        let mut wire=Vec::new();
        let digest=upload(&mut wire,&mut bytes.as_slice(),"op",bytes.len() as u64,&mut submitted,archive).unwrap();
        assert_eq!(digest,full);
        assert_eq!(submitted.as_deref(),Some(if archive {seal} else {full}));
        let end=4+u32::from_le_bytes(wire[..4].try_into().unwrap()) as usize;
        assert_eq!(report_transfer::parse(&wire[end+4..]).unwrap()["receipt"]["sha256"],full);
    }
    let mut submitted=None;
    assert!(upload(&mut Vec::new(),&mut &bytes[..bytes.len()-1],"op",bytes.len() as u64-1,&mut submitted,true).is_err());
    assert!(submitted.is_none());
}

#[cfg(test)]
#[test]
fn host_archive_rejection_keeps_its_details() {
    let mut wire = Vec::new();
    let failure = json!({"requestId":"upload","ok":false,"payload":false,
        "errorCode":"OperationFailed","error":"会话记录无法读取"});
    frame(&mut wire,&serde_json::to_vec(&failure).unwrap()).unwrap();
    let error = response(&mut wire.as_slice(),"upload").unwrap_err();
    assert!(error.is::<Rejected>());
    assert_eq!(error.to_string(),"后台拒绝导入：会话记录无法读取");
}
