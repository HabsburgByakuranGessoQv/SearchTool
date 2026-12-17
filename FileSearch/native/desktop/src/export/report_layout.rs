//! User-selected rendering of the verified historical report stream.
use super::{count, field, require, report_source::ContextReader, result_export::{self, Output}, Result};
use chrono::{DateTime, Utc};
use serde_json::Value;
use std::{fmt::Write as _, sync::atomic::AtomicBool};

#[derive(Clone, Copy)]
pub(super) enum Style { Grouped, Csv, Tsv, Xml, Html }

const WPF_REPORT_BODY: &str = "body{font-family:system-ui,sans-serif;margin:24px}table{border-collapse:collapse}";
const WPF_DETAIL_CELLS: &str = "th,td{border:1px solid #bbb;padding:6px;vertical-align:top;white-space:pre-wrap}";
const WPF_KEYWORD_CELLS: &str = "th,td{border:1px solid #bbb;padding:6px;white-space:pre-wrap;vertical-align:top}";

impl Style {
    pub fn extension(self) -> &'static str {
        match self { Self::Grouped => "txt", Self::Csv => "csv", Self::Tsv => "tsv", Self::Xml => "xml", Self::Html => "html" }
    }
}

#[derive(Clone, Copy)]
enum Column { Path, Position, Word, Context, Rules, Alternative }

impl Column {
    const ALL: [Self; 6] = [Self::Path, Self::Position, Self::Word, Self::Context, Self::Rules, Self::Alternative];

    fn names(self) -> (&'static str, &'static str) {
        match self {
            Self::Path => ("Path", "位置"), Self::Position => ("Position", "命中位置"), Self::Word => ("Word", "命中文字"),
            Self::Context => ("Context", "命中摘录"), Self::Rules => ("Rules", "匹配规则"), Self::Alternative => ("Alternative", "另一种显示"),
        }
    }
}

pub(super) struct Layout {
    style: Style,
    pub mask: u8,
    title: String,
    buffer: Vec<u8>,
    pub context: Option<(u8,u8)>,
    pub keywords_by_file: Option<bool>,
    pub keyword_configured: bool,
    pub include_annotations: bool,
    pub standard: bool,
    pub origin: Option<String>,
}

impl Layout {
    pub fn new(style: Style, mask: u8, title: &str) -> Result<Self> {
        require((1..=63).contains(&mask), "请至少选择一项报告内容")?;
        Self::create(style,mask,title)
    }

    fn create(style: Style, mask: u8, title: &str) -> Result<Self> {
        let title=title.trim();
        require(title.encode_utf16().count()<=256&&!title.contains(['\r','\n','\0']), "报告标题无效或过长")?;
        Ok(Self{style,mask,title:title.into(),buffer:Vec::new(),context:None,keywords_by_file:None,keyword_configured:false,include_annotations:false,standard:false,origin:None})
    }

    pub fn with_annotations(mut self,include:bool)->Self{
        self.include_annotations=include;
        self
    }
    pub fn with_context(mut self, before:&str, after:&str) -> Result<Self> {
        let missing_column = if self.standard { "完整前后文需要选择命中摘录或另一种显示。" } else { "完整前后文需要选择命中摘录或另一种显示" };
        require(self.mask & (8|32) != 0, missing_column)?;
        let invalid_count = if self.standard { "前后行数请输入 0 到 100 的整数。" } else { "前后行数须为 0 到 100 的整数" };
        let parse=|text:&str|->Result<u8>{
            require(!text.is_empty()&&text.bytes().all(|byte|byte.is_ascii_digit()),invalid_count)?;
            Ok(text.parse::<u8>().ok().filter(|value|*value<=100).ok_or(invalid_count)?)
        };
        self.context=Some((parse(before)?,parse(after)?));
        Ok(self)
    }

    pub fn keywords(style:Style,by_file:bool,configured:bool,title:&str)->Result<Self>{
        let mut result=Self::create(style,0,title)?;
        result.keywords_by_file=Some(by_file);
        result.keyword_configured=configured;
        Ok(result)
    }

    fn label(&self,column:Column)->&'static str{
        if self.context.is_some()&&matches!(column,Column::Context){"完整前后文"}else{column.names().1}
    }

    fn columns(mask: u8) -> impl Iterator<Item = Column> {
        Column::ALL.into_iter().enumerate().filter_map(move |(index, column)| (mask & (1 << index) != 0).then_some(column))
    }

    pub fn begin(&mut self, out: &mut Output<'_>, job: &str, boundary: u64) -> Result<()> {
        self.validate_title()?;
        let origin = self.origin.take().unwrap_or_else(|| format!("任务 {job} · 快照边界 {boundary}"));
        if self.standard { out.bom()?; }
        if let Some(by_file)=self.keywords_by_file{return self.keyword_begin(out,&origin,by_file);}
        match self.style {
            Style::Grouped => {
                if !self.standard { out.bom()?; }
                if !self.title.is_empty() { line(out, &self.title)?; }
                line(out, &origin)
            }
            Style::Csv | Style::Tsv => {
                if !self.standard { out.bom()?; }
                if !self.title.is_empty() {
                    result_export::table_row(out, self.separator(), [self.title.clone()], &mut self.buffer)?;
                }
                let context=self.context.is_some();
                let headers=Self::columns(self.mask).map(|c|if context&&matches!(c,Column::Context){"完整前后文".into()}else{c.names().1.into()}).chain(["状态".into()]);
                result_export::table_row(out, self.separator(), headers, &mut self.buffer)?;
                self.row(out, Self::columns(self.mask).map(|c| (c, String::new())), &origin)
            }
            Style::Xml => {
                line(out, "<?xml version=\"1.0\" encoding=\"utf-8\"?><report>")?;
                if !self.title.is_empty() { self.element(out, "title", &self.title)?; }
                self.element(out, "origin", &origin)?;
                line(out, "")
            }
            Style::Html => {
                self.html_begin(out, "内容报告", WPF_DETAIL_CELLS)?;
                if !self.title.is_empty() { self.element(out, "h1", &self.title)?; }
                self.element(out, "p", &origin)?;
                line(out, "<table><thead><tr>")?;
                for column in Self::columns(self.mask) { self.element(out, "th", self.label(column))?; }
                self.element(out, "th", "状态")?;
                line(out, "</tr></thead><tbody>")
            }
        }
    }

    pub fn file(&mut self, out: &mut Output<'_>, path: &str, status: Option<&str>) -> Result<()> {
        if matches!(self.style, Style::Grouped) && (self.standard || self.mask & 1 != 0) {
            if self.standard { out.write(b"\n")?; } else { line(out, "")?; }
            line(out, path)?;
        }
        if let Some(status) = status {
            self.status(out, path, status, false)?;
        }
        Ok(())
    }

    pub fn status(&mut self, out: &mut Output<'_>, path: &str, status: &str, verified_zero: bool) -> Result<()> {
        if self.keywords_by_file.is_some() {
            let kind = if self.standard { "文件/报告状态" } else { "" };
            let count = if verified_zero { "0" } else { "" };
            return self.keyword_row(out, [path, "", "", "", kind, "", count, count, status]);
        }
        if self.standard && matches!(self.style, Style::Grouped) {
            out.write(status.as_bytes())?;
            out.write(b"\n")?;
            return line(out, "");
        }
        let position;
        let status = if self.standard && self.mask & 1 == 0 {
            position = format!("{status}\n位置：{path}");
            &position
        } else {
            status
        };
        self.row(out, Self::columns(self.mask).map(|column| {
            (column, if matches!(column, Column::Path) { path.into() } else { String::new() })
        }), status)
    }

    pub fn annotation(&mut self,out:&mut Output<'_>,path:&str,entry:&super::result_annotations::Entry,boundary:u64)->Result<()>{
        let description = if self.standard {
            let mut fields = entry.cells(boundary);
            if !fields[7].is_empty() {
                let updated = DateTime::parse_from_rfc3339(&fields[7]).map_err(|_| "标记更新时间无效。")?;
                fields[7] = utc_label(updated.with_timezone(&Utc));
            }
            fields[8] = "仅适用于原扫描观察，不代表当前文件或报告中重新检查的内容已查看；不改变检查结论。".into();
            if self.xml_output() {
                require(fields.iter().all(|field| field.chars().all(xml_character)),
                    "备注含 XML 不支持的字符，请选择其他报告格式；原备注未修改。")?;
                if self.keywords_by_file.is_none() {
                    let names = ["mark", "note", "recordSequence", "revision", "commitBoundary", "sourceIdentity",
                        "sourceHash", "updatedUtc", "notice"];
                    out.write(b"<annotation>")?;
                    self.element(out, "path", path)?;
                    for (name, value) in names.into_iter().zip(fields.iter()) {
                        self.element(out, name, value)?;
                    }
                    return line(out, "</annotation>");
                }
            }
            let [mark, note, sequence, revision, commit, source, hash, updated, notice] = fields;
            let time = if updated.is_empty() { "无" } else { &updated };
            let note = if note.is_empty() { "（空）".into() } else { format!("\n{note}") };
            format!("处理标记与备注（非检查结论）：{mark}；原观察序号：{sequence}；标记修订：{revision}；标记提交边界：{commit}；来源指纹：{source}；来源摘要 SHA-256：{hash}；标记更新时间 UTC：{time}。\n{notice}\n备注原文：{note}")
        } else {
            entry.description(boundary)
        };
        if self.keywords_by_file.is_some(){
            let kind = if self.standard { "处理标记与备注（非检查结论）" } else { "处理标记与备注" };
            return self.keyword_row(out,[path,"","","",kind,"","","",&description]);
        }
        if matches!(self.style,Style::Xml){
            out.write(b"<annotation>")?;
            self.element(out,"path",path)?;
            self.element(out,"description",&description)?;
            return line(out,"</annotation>");
        }
        if self.standard { return self.status(out, path, &description, false); }
        self.row(out,Self::columns(self.mask).map(|column|(column,if matches!(column,Column::Path){path.into()}else{String::new()})),&description)
    }

    pub fn hit(&mut self, out: &mut Output<'_>, path: &str, record: &Value, roots: &[Value]) -> Result<()> {
        let mut fields = Vec::new();
        for column in Self::columns(self.mask) {
            if matches!(self.style, Style::Grouped) && matches!(column, Column::Path) { continue; }
            let value=value(column,path,record,roots,self.standard)?;
            fields.push((column, value));
        }
        if self.standard && matches!(self.style, Style::Grouped) {
            if fields.is_empty() { return Ok(()); }
            for (column, value) in fields {
                out.write(format!("{}：{value}\n", self.label(column)).as_bytes())?;
            }
            return line(out, "");
        }
        self.row(out, fields, "")
    }

    pub fn full_hit(&self,out:&mut Output<'_>,path:&str,record:&Value,roots:&[Value],source:&mut ContextReader<'_>,cancel:&AtomicBool)->Result<()>{
        let xml=matches!(self.style,Style::Xml);
        let html=matches!(self.style,Style::Html);
        let delimited=matches!(self.style,Style::Csv|Style::Tsv);
        if xml{out.write(b"<item>")?;}else if html{out.write(b"<tr>")?;}
        let mut first=true;
        for column in Self::columns(self.mask){
            if matches!(self.style,Style::Grouped)&&matches!(column,Column::Path){continue;}
            let (leading,span,trailing)=match column{
                Column::Context=>(String::new(),Some(source.span(record,cancel)?),String::new()),
                Column::Alternative if !record["alternative"].is_null()=>{
                    let alt=&record["alternative"];
                    (format!("{}\n{}\n",alternative_position(alt,self.standard)?,field(alt,"word")?),Some(source.span(alt,cancel)?),format!("\n{}",rule_names(alt,roots)?))
                },
                _=>(value(column,path,record,roots,self.standard)?,None,String::new()),
            };
            let name=if xml{column.names().0}else{"td"};
            if xml||html{out.write(format!("<{name}>").as_bytes())?;}
            else if delimited{
                if !first{out.write(&[self.separator()])?;}
                out.write(b"\"")?;
                let prefix=if leading.is_empty(){if let Some(bounds)=span{source.needs_formula_prefix(bounds,cancel)?}else{false}}
                    else{result_export::needs_formula_prefix(&leading)};
                if prefix{out.write(b"'")?;}
            }else{out.write(format!("{}：",self.label(column)).as_bytes())?;}
            let mut write=|text:&str|->Result<()>{
                if xml||html{out.write(escape(text,xml,self.standard)?.as_bytes())}
                else if delimited{out.write(text.replace('"',"\"\"").as_bytes())}
                else{out.write(text.as_bytes())}
            };
            write(&leading)?;
            if let Some(bounds)=span{source.visit(bounds,cancel,&mut write)?;}
            write(&trailing)?;
            if xml||html{out.write(format!("</{name}>").as_bytes())?;}
            else if delimited{out.write(b"\"")?;}
            else if self.standard {out.write(b"\n")?;}
            else{line(out,"")?;}
            first=false;
        }
        if xml{line(out,"<status></status></item>")}
        else if html{line(out,"<td></td></tr>")}
        else if delimited{
            out.write(&[self.separator()])?;
            line(out,"\"\"")
        }else{line(out,"")}
    }

    fn separator(&self) -> u8 { if matches!(self.style, Style::Tsv) { b'\t' } else { b',' } }

    fn row(&mut self, out: &mut Output<'_>, fields: impl IntoIterator<Item = (Column, String)>, status: &str) -> Result<()> {
        match self.style {
            Style::Grouped => {
                for (column, value) in fields {
                    if !matches!(column, Column::Path) && !value.is_empty() { line(out, &format!("{}：{value}", column.names().1))?; }
                }
                if !status.is_empty() { line(out, &format!("状态：{status}"))?; }
                Ok(())
            }
            Style::Csv | Style::Tsv => result_export::table_row(out, self.separator(),
                fields.into_iter().map(|(_, value)| value).chain([status.into()]), &mut self.buffer),
            Style::Xml | Style::Html => {
                let xml = matches!(self.style, Style::Xml);
                out.write(if xml { b"<item>" } else { b"<tr>" })?;
                for (column, value) in fields { self.element(out, if xml { column.names().0 } else { "td" }, &value)?; }
                self.element(out, if xml { "status" } else { "td" }, status)?;
                line(out, if xml { "</item>" } else { "</tr>" })
            }
        }
    }

    pub fn end(&self, out: &mut Output<'_>) -> Result<()> {
        match self.style {
            Style::Xml if self.keywords_by_file.is_some()=>line(out,"</keywordReport>"),
            Style::Xml => line(out, "</report>"),
            Style::Html => line(out, "</tbody></table></body></html>"),
            _ => Ok(()),
        }
    }

    pub(super) fn xml_output(&self) -> bool {
        matches!(self.style, Style::Xml)
    }

    pub(super) fn validate_title(&self) -> Result<()> {
        require(!self.standard || !self.xml_output() || self.title.chars().all(xml_character),
            "报告标题含有 XML 不支持的字符，请修改后重试。")
    }

    fn element(&self, out: &mut Output<'_>, name: &str, value: &str) -> Result<()> {
        out.write(format!("<{name}>{}</{name}>",escape(value,self.xml_output(),self.standard)?).as_bytes())
    }

    fn html_begin(&self, out: &mut Output<'_>, title: &str, cells: &str) -> Result<()> {
        let style = if self.standard { format!("{WPF_REPORT_BODY}{cells}") }
            else { "table{border-collapse:collapse}th,td{border:1px solid #999;padding:.4em;white-space:pre-wrap}".into() };
        line(out, &format!("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>{title}</title><style>{style}</style></head><body>"))
    }

    fn keyword_begin(&mut self,out:&mut Output<'_>,origin:&str,by_file:bool)->Result<()>{
        let heading=if by_file{"按文件关键词报告"}else{"关键词汇总"};
        let title=if self.title.is_empty(){heading}else{&self.title};
        let note=if self.standard && self.keyword_configured {
            "仅列出已确认命中的配置词。同一逻辑位置的原值和显示值合并计入词合计；实际匹配词可重叠，不能相加推算词合计。不同规则也可重叠。不区分大小写的等价配置词合并，保留首次遇到的配置写法。"
        } else if self.standard {
            "按实际文字精确合并，不合并不同大小写。同一逻辑位置跨规则、配置词和原值/显示值只计一次；配置词来源分项可能重叠，不能相加推算实际文字合计。不同实际文字也可能出现在同一单元格。"
        } else if self.keyword_configured{
            "按规则和配置词聚合。同一逻辑位置的原值和显示值在配置词合计中只计一次；实际匹配词分项可能重叠。"
        }else{"按实际文字精确合并，不合并不同大小写。同一逻辑位置只计一次，配置词来源分项可能重叠。"};
        match self.style{
            Style::Xml=>{
                line(out,"<?xml version=\"1.0\" encoding=\"utf-8\"?><keywordReport>")?;
                self.element(out,"kind",heading)?;
                self.element(out,"title",if self.standard { &self.title } else { title })?;
                self.element(out,"countingNote",note)?;
                if self.standard { self.status(out,"",origin,false) } else { self.element(out,"origin",origin) }
            },
            Style::Html=>{
                self.html_begin(out, if self.standard { heading } else { "关键词报告" }, WPF_KEYWORD_CELLS)?;
                self.element(out,"h1",title)?;
                self.element(out,"p",note)?;
                if !self.standard { self.element(out,"p",origin)?; }
                line(out,"<table><thead><tr>")?;
                for (_,label) in KEYWORDS{self.element(out,"th",label)?;}
                line(out,"</tr></thead><tbody>")?;
                if self.standard { self.status(out,"",origin,false)?; }
                Ok(())
            },
            Style::Csv|Style::Tsv=>{
                if !self.standard { out.write(&[0xef,0xbb,0xbf])?; }
                if !self.standard || !self.title.is_empty() {
                    result_export::table_row(out,self.separator(),[title.to_owned()],&mut self.buffer)?;
                }
                result_export::table_row(out,self.separator(),KEYWORDS.map(|(_,label)|label.to_owned()),&mut self.buffer)?;
                self.status(out,"",note,false)?;
                self.status(out,"",origin,false)
            },
            Style::Grouped=>{
                if self.standard {
                    line(out,&format!("{title}\n{note}\n"))?;
                    self.status(out,"",origin,false)
                } else {
                    out.write(&[0xef,0xbb,0xbf])?;
                    line(out,title)?;
                    line(out,note)?;
                    line(out,origin)
                }
            },
        }
    }

    pub fn keyword_row(&mut self,out:&mut Output<'_>,cells:[&str;9])->Result<()>{
        match self.style{
            Style::Csv|Style::Tsv=>result_export::table_row(out,self.separator(),cells.map(str::to_owned),&mut self.buffer),
            Style::Xml|Style::Html=>{
                let xml=matches!(self.style,Style::Xml);
                out.write(if xml{b"<item>"}else{b"<tr>"})?;
                for ((name,_),value) in KEYWORDS.into_iter().zip(cells){self.element(out,if xml{name}else{"td"},value)?;}
                line(out,if xml{"</item>"}else{"</tr>"})
            },
            Style::Grouped=>{
                for ((_,label),value) in KEYWORDS.into_iter().zip(cells){
                    if !value.is_empty(){
                        let field = format!("{label}：{value}");
                        if self.standard { out.write(field.as_bytes())?; out.write(b"\n")?; }
                        else { line(out,&field)?; }
                    }
                }
                line(out,"")
            },
        }
    }
}

const KEYWORDS:[(&str,&str);9]=[("path","文件位置"),("rule","规则"),("configuredTerm","配置词"),("condition","条件"),
    ("rowKind","行类型"),("actualText","实际匹配词"),("count","命中次数"),("fileCount","命中文件数"),("status","状态")];

fn value(column:Column,path:&str,record:&Value,roots:&[Value],standard:bool)->Result<String>{
    Ok(match column{
        Column::Path=>path.into(),
        Column::Position=>position(record)?,
        Column::Word=>field(record,"word")?.into(),
        Column::Context=>field(record,"context")?.into(),
        Column::Rules=>rule_names(record,roots)?,
        Column::Alternative if !record["alternative"].is_null()=>{
            let alt=&record["alternative"];
            format!("{}\n{}\n{}\n{}",alternative_position(alt,standard)?,field(alt,"word")?,field(alt,"context")?,rule_names(alt,roots)?)
        },
        Column::Alternative=>String::new(),
    })
}

fn alternative_position(record: &Value, standard: bool) -> Result<String> {
    let position = position(record)?;
    Ok(if standard && record["location"].is_null() { format!("字符位置 {position}") } else { position })
}

fn position(record: &Value) -> Result<String> {
    Ok(match record["location"].as_str() {
        Some(location) => location.into(),
        None => (count(record, "offset")? + 1).to_string(),
    })
}

fn rule_names(record: &Value, roots: &[Value]) -> Result<String> {
    let mask = count(record, "roots")?;
    let mut names = Vec::new();
    for (index, root) in roots.iter().enumerate() {
        if mask & (1 << index) != 0 { names.push(field(root, "name")?); }
    }
    Ok(names.join("、"))
}

fn line(out: &mut Output<'_>, text: &str) -> Result<()> {
    out.write(text.as_bytes())?;
    out.write(b"\r\n")
}

pub(super) fn xml_character(ch: char) -> bool {
    matches!(ch, '\t' | '\n' | '\r' | '\u{20}'..='\u{d7ff}' | '\u{e000}'..='\u{fffd}' | '\u{10000}'..='\u{10ffff}')
}

pub(super) fn utc_label(time: DateTime<Utc>) -> String {
    format!("{}.{:07}+00:00", time.format("%Y-%m-%dT%H:%M:%S"), time.timestamp_subsec_nanos() / 100)
}

fn escape(value:&str,xml:bool,standard:bool)->Result<String>{
    let mut escaped = String::with_capacity(value.len());
    for ch in value.chars() {
        if xml {
            require(xml_character(ch), "报告含 XML 不支持的字符")?;
        }
        match ch {
            '&' => escaped.push_str("&amp;"), '<' => escaped.push_str("&lt;"), '>' => escaped.push_str("&gt;"),
            '"' => escaped.push_str("&quot;"), '\r' if xml => escaped.push_str("&#xD;"),
            ch if standard && !xml && (matches!(ch, '\'' | '+') || !(' '..='~').contains(&ch)) =>
                write!(escaped, "&#x{:X};", ch as u32)?,
            '\'' => escaped.push_str("&#39;"),
            _ => escaped.push(ch),
        }
    }
    Ok(escaped)
}
