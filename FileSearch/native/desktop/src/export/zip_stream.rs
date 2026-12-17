//! Bounded classic/ZIP64 writer. Compression/CRC use the existing locked
//! crates. Data descriptors allow a single streaming pass without seeking
//! or keeping uncompressed file payloads in memory.
use super::{require,Result,package_entry::safe_relative};
use flate2::{write::DeflateEncoder,Compression};
use std::io::{self,Write};

pub(super) const INPUT_LIMIT:u64=16*1024*1024*1024;
pub(super) const OUTPUT_LIMIT:u64=17*1024*1024*1024;
const U32_SENTINEL:u64=u32::MAX as u64;
const U16_SENTINEL:usize=u16::MAX as usize;
const UTF8:u16=0x0800;
const DESCRIPTOR:u16=8;
fn u16le(w:&mut impl Write,n:u16)->io::Result<()>{w.write_all(&n.to_le_bytes())}
fn u32le(w:&mut impl Write,n:u32)->io::Result<()>{w.write_all(&n.to_le_bytes())}
fn u64le(w:&mut impl Write,n:u64)->io::Result<()>{w.write_all(&n.to_le_bytes())}
fn needs_size64(size:u64,method:u16)->bool{
    // Deflate is streamed: reserve early for possible expansion. The
    // post-compression guard remains authoritative at the 32-bit limit.
    size>=U32_SENTINEL||method==8&&size>=2*1024*1024*1024
}
struct Counted<W>{inner:W,pos:u64}
impl<W:Write> Write for Counted<W>{
    fn write(&mut self,b:&[u8])->io::Result<usize>{
        if b.len() as u64>OUTPUT_LIMIT-self.pos{return Err(io::Error::other("ZIP 超过 17 GiB 输出预算"));}
        let n=self.inner.write(b)?;self.pos+=n as u64;Ok(n)
    }
    fn flush(&mut self)->io::Result<()>{self.inner.flush()}
}
struct Checked<W>{inner:W,crc:crc32fast::Hasher,bytes:u64,limit:u64}
impl<W:Write> Checked<W>{
    fn new(inner:W,limit:u64)->Self{Self{inner,crc:crc32fast::Hasher::new(),bytes:0,limit}}
    fn finish(self)->(W,u32,u64){(self.inner,self.crc.finalize(),self.bytes)}
}
impl<W:Write> Write for Checked<W>{
    fn write(&mut self,b:&[u8])->io::Result<usize>{
        if b.len() as u64>self.limit-self.bytes{return Err(io::Error::other("ZIP 条目超过声明大小"));}
        let n=self.inner.write(b)?;self.crc.update(&b[..n]);self.bytes+=n as u64;Ok(n)
    }
    fn flush(&mut self)->io::Result<()>{self.inner.flush()}
}
struct Central{name:String,offset:u64,crc:u32,packed:u64,raw:u64,method:u16,flags:u16,date:u16,time:u16,attrs:u32,size64:bool}
pub(super) struct Zip<W>{out:Counted<W>,entries:Vec<Central>,names:std::collections::HashMap<String,(String,bool,bool)>,name_bytes:usize,poisoned:bool}
impl<W:Write> Zip<W>{
    pub fn new(out:W)->Self{Self{out:Counted{inner:out,pos:0},entries:vec![],names:Default::default(),name_bytes:0,poisoned:false}}
    // A directory can first be implicit in a selected child's name and
    // later be an explicit result. Refuse a file at any directory prefix.
    fn admit(&mut self,name:&str,directory:bool)->Result<()>{
        let path=name.trim_end_matches('/');
        let parts=path.split('/').collect::<Vec<_>>();
        let mut prefix=String::new();
        for (index,part) in parts.iter().enumerate(){
            if index>0{prefix.push('/');}prefix.push_str(part);
            let last=index+1==parts.len();let dir=!last||directory;
            let key=prefix.to_uppercase();
            if let Some((spelling,existing,written))=self.names.get_mut(&key){
                require(*spelling==prefix&&*existing==dir&&(!last||!*written),"ZIP 名称或目录前缀冲突")?;
                if last{*written=true;}
            }else{
                require(self.names.len()<200000&&key.len()+prefix.len()<=32*1024*1024-self.name_bytes,"ZIP 目录节点超过预算")?;
                self.name_bytes+=key.len()+prefix.len();
                self.names.insert(key,(prefix.clone(),dir,last));
            }
        }
        Ok(())
    }
    pub fn entry<T>(&mut self,name:&str,size:u64,stored:bool,directory:bool,date:u16,time:u16,
        write:impl FnOnce(&mut dyn Write)->Result<T>)->Result<T>{
        require(!self.poisoned,"ZIP 事务已失效")?;
        require(self.entries.len()<100002&&size<=INPUT_LIMIT&&name.len()<=1024&&
            directory==name.ends_with('/')&&!name.ends_with("//")&&safe_relative(name.trim_end_matches('/')),"ZIP 条目名称或数量无效")?;
        require(!directory||size==0,"目录条目不能含正文")?;
        self.admit(name,directory)?;
        self.poisoned=true;
        let offset=self.out.pos;
        let method=if stored||directory||size==0{0}else{8};
        let size64=needs_size64(size,method);
        let version=if size64||offset>=U32_SENTINEL{45}else{20};
        let flags=if directory{UTF8}else{UTF8|DESCRIPTOR};
        let w=&mut self.out;
        let local_size=if size64{u32::MAX}else{0};
        u32le(w,0x04034b50)?;u16le(w,version)?;u16le(w,flags)?;u16le(w,method)?;
        u16le(w,time)?;u16le(w,date)?;u32le(w,0)?;u32le(w,local_size)?;u32le(w,local_size)?;
        u16le(w,name.len() as u16)?;u16le(w,if size64{20}else{0})?;w.write_all(name.as_bytes())?;
        // Bit 3: local CRC/sizes are provisional. ZIP64 local extra always
        // contains both sizes, in uncompressed/compressed order.
        if size64{u16le(w,1)?;u16le(w,16)?;u64le(w,0)?;u64le(w,0)?;}
        let start=w.pos;
        let (result,crc,raw)=if method==0{
            let mut sink=Checked::new(&mut *w,size);
            let result=write(&mut sink)?;let (_,crc,raw)=sink.finish();(result,crc,raw)
        }else{
            let encoder=DeflateEncoder::new(&mut *w,Compression::default());
            let mut sink=Checked::new(encoder,size);
            let result=write(&mut sink)?;let (encoder,crc,raw)=sink.finish();encoder.finish()?;
            (result,crc,raw)
        };
        require(raw==size,"ZIP 条目读取不完整")?;
        let packed=w.pos-start;
        require(size64||packed<U32_SENTINEL&&raw<U32_SENTINEL,"经典ZIP条目越界，拒绝截断")?;
        if !directory{
            u32le(w,0x08074b50)?;u32le(w,crc)?;
            if size64{u64le(w,packed)?;u64le(w,raw)?;}
            else{u32le(w,packed as u32)?;u32le(w,raw as u32)?;}
        }
        self.entries.push(Central{name:name.into(),offset,crc,packed,raw,method,flags,date,time,attrs:if directory{16}else{0},size64});
        self.poisoned=false;Ok(result)
    }
    pub fn set_last_attributes(&mut self,attributes:u32)->Result<()>{
        require(!self.poisoned,"ZIP 条目未完成")?;
        let entry=self.entries.last_mut().ok_or("ZIP 缺少条目")?;
        require(entry.attrs&16==0,"不复制目录属性")?;
        entry.attrs=attributes&0x27;Ok(())
    }
    pub fn finish(mut self)->Result<W>{
        require(!self.poisoned,"ZIP 条目未完成，拒绝结束记录")?;
        let start=self.out.pos;let w=&mut self.out;
        let mut any64=false;
        for e in &self.entries{
            let offset64=e.offset>=U32_SENTINEL;
            let version=if e.size64||offset64{45}else{20};
            any64|=version==45;
            let extra_len=(if e.size64{16}else{0})+(if offset64{8}else{0});
            u32le(w,0x02014b50)?;u16le(w,version)?;u16le(w,version)?;u16le(w,e.flags)?;u16le(w,e.method)?;
            u16le(w,e.time)?;u16le(w,e.date)?;u32le(w,e.crc)?;
            u32le(w,if e.size64{u32::MAX}else{e.packed as u32})?;u32le(w,if e.size64{u32::MAX}else{e.raw as u32})?;
            u16le(w,e.name.len() as u16)?;u16le(w,if extra_len>0{extra_len+4}else{0})?;u16le(w,0)?;u16le(w,0)?;u16le(w,0)?;
            u32le(w,e.attrs)?;u32le(w,if offset64{u32::MAX}else{e.offset as u32})?;w.write_all(e.name.as_bytes())?;
            if extra_len>0{
                u16le(w,1)?;u16le(w,extra_len)?;
                if e.size64{u64le(w,e.raw)?;u64le(w,e.packed)?;}
                if offset64{u64le(w,e.offset)?;}
            }
        }
        let length=w.pos-start;let count=self.entries.len();
        if any64||count>=U16_SENTINEL||start>=U32_SENTINEL||length>=U32_SENTINEL{
            let end=w.pos;
            u32le(w,0x06064b50)?;u64le(w,44)?;u16le(w,45)?;u16le(w,45)?;
            u32le(w,0)?;u32le(w,0)?;u64le(w,count as u64)?;u64le(w,count as u64)?;u64le(w,length)?;u64le(w,start)?;
            u32le(w,0x07064b50)?;u32le(w,0)?;u64le(w,end)?;u32le(w,1)?;
        }
        let count16=count.min(U16_SENTINEL) as u16;
        u32le(w,0x06054b50)?;u16le(w,0)?;u16le(w,0)?;u16le(w,count16)?;u16le(w,count16)?;
        u32le(w,length.min(U32_SENTINEL) as u32)?;u32le(w,start.min(U32_SENTINEL) as u32)?;u16le(w,0)?;w.flush()?;
        Ok(self.out.inner)
    }
}
#[cfg(test)]
mod tests{
    use super::*;
    #[test]fn zip_rejects_bad_entries_and_cannot_finish_after_short_write(){
        let mut zip=Zip::new(Vec::new());
        for name in ["../escape","x/../y","NUL","..","C:bad"]{
            assert!(zip.entry(name,0,true,false,33,0,|_|Ok(())).is_err());
        }
        assert!(zip.entry("one.txt",2,false,false,33,0,|w|{w.write_all(b"x")?;Ok(())}).is_err());
        assert!(zip.finish().is_err());
        let mut zip=Zip::new(Vec::new());
        zip.entry("One",1,true,false,33,0,|w|{w.write_all(b"x")?;Ok(())}).unwrap();
        assert!(zip.entry("one/",0,true,true,33,0,|_|Ok(())).is_err());
        zip.entry("folder/child",1,true,false,33,0,|w|{w.write_all(b"x")?;Ok(())}).unwrap();
        assert!(zip.entry("folder",0,true,false,33,0,|_|Ok(())).is_err());
        zip.entry("folder/",0,true,true,33,0,|_|Ok(())).unwrap();
        let bytes=zip.finish().unwrap();
        assert_eq!(&bytes[..4],b"PK\x03\x04");
        assert_eq!(&bytes[bytes.len()-22..bytes.len()-18],b"PK\x05\x06");
    }
    #[test]fn zip64_thresholds_are_reserved_before_writing(){
        assert!(!needs_size64(U32_SENTINEL-1,0));
        assert!(needs_size64(U32_SENTINEL,0));
        assert!(!needs_size64(2*1024*1024*1024-1,8));
        assert!(needs_size64(2*1024*1024*1024,8));
        let mut zip=Zip::new(Vec::new());
        zip.entry("small",3,false,false,33,0,|w|{w.write_all(b"abc")?;Ok(())}).unwrap();
        let bytes=zip.finish().unwrap();
        assert_eq!(u16::from_le_bytes(bytes[4..6].try_into().unwrap()),20);
        assert!(!bytes.windows(4).any(|w|w==b"PK\x06\x06"));
    }
}
