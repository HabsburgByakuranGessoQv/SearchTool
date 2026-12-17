//! Verified reader text, independent of the limited hit-context strings.
//! UTF-16 code units remain in an exclusive spool until the final epoch
//! and every reported physical position have been checked.
use super::{count,field,require,Result,report_transfer::exact,result_report::{next_record,record_valid,scratch,RECORD_KEYS},
    result_export::{cancelled,Output},package_entry::Digest};
use base64::{engine::general_purpose::STANDARD,Engine};
use serde_json::{json,Value};
use std::{fs::File,io::{BufReader,BufWriter,Read,Seek,SeekFrom,Write},path::Path,sync::atomic::AtomicBool};
const LIMIT:u64=super::report_transfer::LIMIT;
pub(super) type Range=(u64,u64);
pub(super) struct VerifiedSource{file:File,ranges:Vec<Range>,units:u64,pub start:u64}
fn source_record(v:&Value)->Result<()>{
    require(exact(v,&RECORD_KEYS)&&v["reset"]==false&&
        ["offset","length","roots","contextOffset"].iter().all(|k|v[*k].as_u64()==Some(0))&&
        ["word","context","alternative","location"].iter().all(|k|v[*k].is_null()),"报告源文记录字段无效")
}
fn ranges(v:&Value)->Result<Vec<Range>>{
    let rows=v.as_array().ok_or("报告源文范围格式无效")?;
    require(rows.len()<=10000,"报告源文范围数量超限")?;
    let mut end=0;
    let mut result=Vec::with_capacity(rows.len());
    for r in rows{
        require(exact(r,&["offset","length"]),"报告源文范围字段无效")?;
        let start=count(r,"offset")?;let length=count(r,"length")?;
        require(start>=end&&length<=i32::MAX as u64&&start<=i64::MAX as u64-length,"报告源文范围无效")?;
        end=start+length;result.push((start,end));
    }
    Ok(result)
}
fn contains(ranges:&[Range],offset:u64,length:u64)->bool{
    if ranges.is_empty(){return true;}
    let index=ranges.partition_point(|r|r.0<=offset);
    index>0&&offset<ranges[index-1].1&&offset+length<=ranges[index-1].1
}
struct Window<'a>{file:&'a mut File,buffer:Vec<u8>,start:u64,len:usize,units:u64}
impl<'a> Window<'a>{
    fn new(file:&'a mut File,units:u64)->Self{Self{file,buffer:vec![0;65536],start:u64::MAX,len:0,units}}
    fn unit(&mut self,index:u64)->Result<u16>{
        require(index<self.units,"报告源文位置超出范围")?;
        let byte=index*2;
        if byte<self.start||byte-self.start>=self.len as u64{
            self.start=byte/65536*65536;
            self.len=(self.units*2-self.start).min(65536) as usize;
            self.file.seek(SeekFrom::Start(self.start))?;self.file.read_exact(&mut self.buffer[..self.len])?;
        }
        let i=(byte-self.start) as usize;
        Ok(u16::from_le_bytes([self.buffer[i],self.buffer[i+1]]))
    }
    fn validate(&mut self,record:&Value,ranges:&[Range],cancel:&AtomicBool)->Result<()>{
        let offset=count(record,"offset")?;let length=count(record,"length")?;
        require(offset<=self.units&&length<=self.units-offset&&contains(ranges,offset,length),"命中超出源文或可匹配范围")?;
        for (i,unit) in field(record,"word")?.encode_utf16().enumerate(){
            if i%4096==0{cancelled(cancel)?;}
            require(self.unit(offset+i as u64)?==unit,"命中文字与已验证源文不一致")?;
        }
        Ok(())
    }
}

#[derive(Clone, Copy)]
pub(super) enum LineEndings { All, WindowsOnly, WindowsAndLf, WindowsAndCr }

impl LineEndings {
    pub fn for_row(request: &Value, provider: &Value) -> Result<Self> {
        if provider.as_str().is_some_and(|value| value == "document" || value.starts_with("document:")) {
            return Ok(Self::All);
        }
        Ok(match request["textLineEndings"].as_str() {
            Some("All") => Self::All,
            Some("WindowsOnly") => Self::WindowsOnly,
            Some("WindowsAndLf") => Self::WindowsAndLf,
            Some("WindowsAndCr") => Self::WindowsAndCr,
            None if request["textLineEndings"].is_null() => Self::All,
            _ => return Err("冻结任务的换行方式无效".into()),
        })
    }
}

pub(super) struct ContextReader<'a> {
    window: Window<'a>,
    ranges: &'a [Range],
    mode: LineEndings,
    lines: (u8, u8),
    cached: Option<(Range, Range, Range)>,
}

impl ContextReader<'_> {
    pub fn span(&mut self, record: &Value, cancel: &AtomicBool) -> Result<Range> {
        let offset = count(record, "offset")?;
        let end = offset.checked_add(count(record, "length")?).ok_or("命中位置过长")?;
        let bounds = if self.ranges.is_empty() { (0, self.window.units) } else {
            let index = self.ranges.partition_point(|range| range.0 <= offset);
            *self.ranges.get(index.checked_sub(1).ok_or("命中不在读取范围")?).ok_or("命中不在读取范围")?
        };
        require(bounds.0 <= offset && offset < end && end <= bounds.1, "命中超出读取范围")?;
        if let Some((cached_bounds, line, context)) = self.cached {
            if cached_bounds == bounds && line.0 <= offset && end <= line.1 { return Ok(context); }
        }
        let line = (self.line_start(offset, bounds, cancel)?, self.line_end(end, bounds, cancel)?);
        let (mut start, mut finish) = line;
        for _ in 0..self.lines.0 {
            if start == bounds.0 { break; }
            let mut previous = start - 1;
            if previous > bounds.0 && self.window.unit(previous)? == 10 && self.window.unit(previous - 1)? == 13 { previous -= 1; }
            start = self.line_start(previous, bounds, cancel)?;
        }
        for _ in 0..self.lines.1 {
            if finish == bounds.1 { break; }
            let newline = self.break_length(finish, bounds)?;
            finish = self.line_end(finish + newline, bounds, cancel)?;
        }
        if self.line_start(end, bounds, cancel)? == line.0 {
            self.cached = Some((bounds, line, (start, finish)));
        }
        Ok((start, finish))
    }

    fn line_start(&mut self, offset: u64, (lower, upper): Range, cancel: &AtomicBool) -> Result<u64> {
        for index in (lower..offset).rev() {
            if index % 4096 == 0 { cancelled(cancel)?; }
            match self.window.unit(index)? {
                10 if (index > lower && self.window.unit(index - 1)? == 13) ||
                    matches!(self.mode, LineEndings::All | LineEndings::WindowsAndLf) => return Ok(index + 1),
                13 if index + 1 < upper && self.window.unit(index + 1)? == 10 => {
                    if index + 2 <= offset { return Ok(index + 2); }
                }
                13 if matches!(self.mode, LineEndings::All | LineEndings::WindowsAndCr) => return Ok(index + 1),
                _ => {}
            }
        }
        Ok(lower)
    }

    fn break_length(&mut self, index: u64, (lower, upper): Range) -> Result<u64> {
        Ok(match self.window.unit(index)? {
            13 if index + 1 < upper && self.window.unit(index + 1)? == 10 => 2,
            10 if (index > lower && self.window.unit(index - 1)? == 13) ||
                matches!(self.mode, LineEndings::All | LineEndings::WindowsAndLf) => 1,
            13 if matches!(self.mode, LineEndings::All | LineEndings::WindowsAndCr) => 1,
            _ => 0,
        })
    }

    fn line_end(&mut self, mut offset: u64, bounds: Range, cancel: &AtomicBool) -> Result<u64> {
        while offset < bounds.1 {
            if offset % 4096 == 0 { cancelled(cancel)?; }
            if self.break_length(offset, bounds)? != 0 { break; }
            offset += 1;
        }
        Ok(offset)
    }

    pub fn needs_formula_prefix(&mut self, (start, end): Range, cancel: &AtomicBool) -> Result<bool> {
        for offset in start..end {
            if offset % 4096 == 0 { cancelled(cancel)?; }
            let unit = self.window.unit(offset)?;
            if offset == start && matches!(unit, 9 | 10 | 13) { return Ok(true); }
            let Some(ch) = char::from_u32(u32::from(unit)) else { return Ok(false); };
            if !ch.is_whitespace() { return Ok(super::result_export::formula_initial(ch)); }
        }
        Ok(false)
    }

    pub fn visit(&mut self, (mut start, end): Range, cancel: &AtomicBool, mut write: impl FnMut(&str) -> Result<()>) -> Result<()> {
        let mut units = [0u16; 4096];
        while start < end {
            cancelled(cancel)?;
            let mut n = (end - start).min(units.len() as u64) as usize;
            for (i, unit) in units[..n].iter_mut().enumerate() { *unit = self.window.unit(start + i as u64)?; }
            if start + (n as u64) < end && (0xd800..=0xdbff).contains(&units[n - 1]) { n -= 1; }
            require(n > 0, "报告正文包含无效 UTF-16")?;
            write(&String::from_utf16(&units[..n])?)?;
            start += n as u64;
        }
        Ok(())
    }
}

impl VerifiedSource{
    pub fn context(&mut self, mode: LineEndings, lines: (u8, u8)) -> ContextReader<'_> {
        ContextReader { window: Window::new(&mut self.file, self.units), ranges: &self.ranges, mode, lines, cached: None }
    }
    pub fn read(evidence:&mut File,parent:&Path,expected:u64,roots:usize,document:bool,cancel:&AtomicBool)->Result<Self>{
        evidence.seek(SeekFrom::Start(0))?;
        let mut reader=BufReader::with_capacity(65536,&mut *evidence);
        let mut body=BufWriter::with_capacity(65536,scratch(parent)?);
        let mut line=Vec::new();let mut bytes=0u64;let mut start=None;let mut seen=0u64;let mut previous=None;
        let mut source_bytes=0u64;let mut source_ranges:Option<Vec<Range>>=None;let mut last_end=0u64;
        let mut hash=Digest::new()?;
        while let Some(v)=next_record(&mut reader,&mut line)?{
            cancelled(cancel)?;
            bytes+=line.len() as u64;
            if !v["ranges"].is_null(){
                source_record(&v)?;
                require(start.is_some()&&source_ranges.is_none()&&source_bytes==0&&v["source"].is_null(),"报告源文范围顺序无效")?;
                source_ranges=Some(ranges(&v["ranges"])?);
            }else if !v["source"].is_null(){
                source_record(&v)?;
                require(start.is_some()&&source_ranges.is_some(),"报告源文块缺少范围")?;
                let encoded=field(&v,"source")?;
                require(encoded.len()<=16384usize.div_ceil(3)*4,"报告源文块过长")?;
                let raw=STANDARD.decode(encoded)?;
                require((2..=16384).contains(&raw.len())&&raw.len()%2==0&&raw.len() as u64<=LIMIT-source_bytes,"报告源文UTF-16块无效")?;
                body.write_all(&raw)?;hash.update(&raw)?;source_bytes+=raw.len() as u64;
            }else{
                match record_valid(&v,roots,document)?{
                    None=>{
                        body.flush()?;body.get_mut().set_len(0)?;body.seek(SeekFrom::Start(0))?;
                        start=Some(bytes);seen=0;previous=None;source_bytes=0;source_ranges=None;last_end=0;hash=Digest::new()?;
                    },
                    Some(key)=>{
                        require(start.is_some()&&previous.is_none_or(|p|p<key),"报告源文命中顺序无效")?;
                        let current=source_ranges.as_ref().ok_or("报告源文命中缺少范围")?;
                        require(contains(current,key.0,key.1),"报告命中超出读取范围")?;
                        last_end=last_end.max(key.0+key.1);
                        if !v["alternative"].is_null(){
                            let alt=&v["alternative"];let offset=count(alt,"offset")?;let length=count(alt,"length")?;
                            require(contains(current,offset,length),"报告合并命中超出读取范围")?;
                            last_end=last_end.max(offset+length);
                        }
                        seen+=1;previous=Some(key);
                    }
                }
            }
        }
        drop(reader);body.flush()?;
        let mut file=body.into_inner().map_err(|e|e.into_error())?;
        let start=start.ok_or("报告源文缺少重置")?;
        let ranges=source_ranges.ok_or("报告源文缺少读取范围")?;
        let units=source_bytes/2;
        require(seen==expected&&(!document||expected==0||!ranges.is_empty())&&last_end<=units&&
            ranges.iter().all(|r|r.1<=units)&&file.metadata()?.len()==source_bytes,"报告源文长度、范围或计数不一致")?;
        file.seek(SeekFrom::Start(0))?;
        let actual=super::package_entry::sha256(&mut file,source_bytes)?;
        require(actual==hash.finish()?,"报告源文暂存摘要不一致")?;
        // Exact matching uses UTF-16 code units, not UTF-8 byte indices.
        let mut window=Window::new(&mut file,units);
        evidence.seek(SeekFrom::Start(start))?;
        let mut reader=BufReader::with_capacity(65536,evidence);
        while let Some(v)=next_record(&mut reader,&mut line)?{
            cancelled(cancel)?;
            if !v["source"].is_null()||!v["ranges"].is_null(){continue;}
            require(record_valid(&v,roots,document)?.is_some(),"最终源文段出现重置")?;
            window.validate(&v,&ranges,cancel)?;
            if !v["alternative"].is_null(){window.validate(&v["alternative"],&ranges,cancel)?;}
        }
        // Reject a range boundary splitting a surrogate pair.
        for &(a,b) in &ranges{
            cancelled(cancel)?;
            for index in [a,b]{
                if index>0&&index<units{
                    require(!((0xD800..=0xDBFF).contains(&window.unit(index-1)?)&&
                        (0xDC00..=0xDFFF).contains(&window.unit(index)?)),"报告读取范围拆分UTF-16代理对")?;
                }
            }
        }
        Ok(Self{file,ranges,units,start})
    }
    pub fn emit(&mut self,out:&mut Output<'_>,item:&str,cancel:&AtomicBool)->Result<()>{
        out.line(&json!({"kind":"source-begin","itemId":item,"utf16Units":self.units,
            "ranges":self.ranges.iter().map(|&(a,b)|json!({"offset":a,"length":b-a})).collect::<Vec<_>>() }))?;
        self.file.seek(SeekFrom::Start(0))?;
        let mut raw=vec![0u8;16384];let mut offset=0u64;
        let mut pending=None;
        while offset<self.units{
            cancelled(cancel)?;
            let available=self.units-offset-u64::from(pending.is_some());
            let n=available.min(8192) as usize;
            self.file.read_exact(&mut raw[..n*2])?;
            let mut units=Vec::with_capacity(n+1);
            if let Some(last)=pending.take(){units.push(last);}
            units.extend(raw[..n*2].chunks_exact(2).map(|b|u16::from_le_bytes([b[0],b[1]])));
            if offset+(units.len() as u64)<self.units&&units.last().is_some_and(|v|(0xD800..=0xDBFF).contains(v)){
                pending=units.pop();
            }
            require(!units.is_empty(),"报告源文UTF-16无效")?;
            let text=String::from_utf16(&units)?;
            out.line(&json!({"kind":"source-chunk","itemId":item,"offset":offset,"utf16Units":units.len(),"text":text}))?;
            offset+=units.len() as u64;
        }
        require(pending.is_none(),"报告源文末尾不完整")?;
        out.line(&json!({"kind":"source-end","itemId":item,"utf16Units":offset}))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn context_bounds_respect_crlf_and_reader_regions_without_splitting_surrogates(){
        let parent=std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap());
        let mut file=scratch(&parent).unwrap();
        let prior="不可越界\r\n";
        let line="=".to_owned()+&"a".repeat(4094)+"😀命中\r结尾";
        let text=format!("{prior}{line}\n下一行\r\n范围外");
        let raw=text.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<_>>();
        file.write_all(&raw).unwrap();
        let lower=prior.encode_utf16().count() as u64;
        let upper=(text.encode_utf16().count()-"\r\n范围外".encode_utf16().count()) as u64;
        let offset=(prior.to_owned()+&line[..line.find("命中").unwrap()]).encode_utf16().count() as u64;
        let hit=json!({"offset":offset,"length":2});
        let mut source=VerifiedSource{file,ranges:vec![(lower,upper)],units:raw.len() as u64/2,start:0};
        let cancel=AtomicBool::new(false);
        let mut reader=source.context(LineEndings::All,(1,1));
        let bounds=reader.span(&hit,&cancel).unwrap();
        assert!(reader.needs_formula_prefix(bounds,&cancel).unwrap());
        let mut actual=String::new();
        reader.visit(bounds,&cancel,|part|{actual.push_str(part);Ok(())}).unwrap();
        assert_eq!(actual,line);
        let mut windows=source.context(LineEndings::WindowsOnly,(0,0));
        assert_eq!(windows.span(&hit,&cancel).unwrap(),(lower,upper));
    }
}
