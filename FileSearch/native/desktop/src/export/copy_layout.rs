//! One bounded naming tree for ZIP and directory exports. Source path
//! components are labels only; a member's opaque name never becomes a path.
use super::{field,require,Result,package_entry::{safe_relative,sha256}};
use serde_json::{json,Value};
use std::{collections::{HashMap,HashSet},path::{Path,PathBuf,Component}};

const FOLDER_NAME_LIMIT: usize = 80;

pub(super) fn limit_folder_name(name: &str) -> &str {
    let mut units = 0;
    for (offset, character) in name.char_indices() {
        units += character.len_utf16();
        if units > FOLDER_NAME_LIMIT { return &name[..offset]; }
    }
    name
}

pub(super) fn is_format_character(character: char) -> bool {
    matches!(character,
        '\u{ad}' | '\u{600}'..='\u{605}' | '\u{61c}' | '\u{6dd}' | '\u{70f}' | '\u{890}'..='\u{891}' |
        '\u{8e2}' | '\u{180e}' | '\u{200b}'..='\u{200f}' | '\u{202a}'..='\u{202e}' |
        '\u{2060}'..='\u{2064}' | '\u{2066}'..='\u{206f}' | '\u{feff}' | '\u{fff9}'..='\u{fffb}' |
        '\u{110bd}' | '\u{110cd}' | '\u{13430}'..='\u{1343f}' | '\u{1bca0}'..='\u{1bca3}' |
        '\u{1d173}'..='\u{1d17a}' | '\u{e0001}' | '\u{e0020}'..='\u{e007f}')
}

pub(super) fn validate_folder_name(name: &str) -> Result<()> {
    // The frozen dialog rejects Unicode format characters as well as Windows path characters.
    let has_format = name.chars().any(is_format_character);
    let clock_device = name.split('.').next().is_some_and(|stem| stem.trim_end_matches(' ').eq_ignore_ascii_case("CLOCK$"));
    require(name == name.trim() && name == limit_folder_name(name) && safe_relative(name) && !name.contains('/')
        && !has_format && !clock_device, "请输入不含路径分隔符、保留名称及末尾空格的文件夹名，最多 80 字。")
}

#[derive(Clone,Copy,Debug,Default)]
pub(super) struct Options{pub layout:i32,pub conflict:i32,pub parents:i32,pub metadata:bool}
impl Options{
    pub fn parse(layout:i32,conflict:i32,parents:i32,metadata:bool)->Result<Self>{
        require((0..=3).contains(&layout)&&(0..=1).contains(&conflict)&&(0..=2).contains(&parents),"副本布局或选择方式无效")?;
        Ok(Self{layout,conflict:if layout==0{0}else{conflict},parents,metadata})
    }
    pub fn receipt(self)->Value{json!({"layout":(["numbered","source-roots","common-directory","flat"][self.layout as usize]),
        "conflict":(["rename","fail"][self.conflict as usize]),"parents":(["both","prefer-contained","prefer-parent"][self.parents as usize]),
        "preserveMetadata":self.metadata})}
}
pub(super) fn segment(raw:&str)->Result<String>{
    let mut label=String::new();let mut units=0;
    for c in raw.chars(){
        let c=if c.is_control()||matches!(c,'<'|'>'|':'|'"'|'|'|'?'|'*'|'/'|'\\'|'\u{202a}'..='\u{202e}'|'\u{2066}'..='\u{2069}'|'\u{200b}'..='\u{200f}'|'\u{feff}'){'_'}else{c};
        if units+c.len_utf16()>144{break;}
        label.push(c);units+=c.len_utf16();
    }
    let mut label=label.trim_end_matches(['.',' ']).to_owned();
    if label.is_empty()||label=="."||label==".."{label="_".into();}
    if raw.encode_utf16().count()>144{
        let digest=sha256(raw.as_bytes(),raw.len() as u64)?;
        label.push('~');label.push_str(&digest[..12]);
    }
    if !safe_relative(&label)||label.split('.').next().is_some_and(|s|s.trim_end().eq_ignore_ascii_case("CLOCK$")){
        label.insert(0,'_');
    }
    require(safe_relative(&label)&&!label.contains('/'),"副本名称无法安全表示")?;Ok(label)
}
#[derive(Default)]
struct Node{
    label:String,directory:bool,written:bool,
    sources:HashMap<String,usize>,labels:HashSet<String>,suffixes:HashMap<String,u32>,
}
pub(super) struct Names{
    roots:Vec<PathBuf>,common:Option<PathBuf>,options:Options,nodes:Vec<Node>,bytes:usize,
}
impl Names{
    pub fn new(roots:&[PathBuf],options:Options)->Result<Self>{
        require(!roots.is_empty(),"原查找范围为空")?;
        let mut common=None;
        if options.layout==2{
            let mut candidate=roots[0].clone();
            for root in roots{
                while !root.starts_with(&candidate){
                    require(candidate.pop()&&candidate.is_absolute(),"来源跨磁盘，没有共同目录，请按来源保存")?;
                }
            }
            common=Some(candidate);
        }
        Ok(Self{roots:roots.to_vec(),common,options,nodes:vec![Node{directory:true,..Default::default()}],bytes:0})
    }
    fn child(&mut self,parent:usize,key:String,raw:&str,directory:bool)->Result<usize>{
        if let Some(&index)=self.nodes[parent].sources.get(&key){
            require(self.nodes[index].directory==directory,"文件及目录身份冲突")?;return Ok(index);
        }
        let label=segment(raw)?;
        let node=&mut self.nodes[parent];let mut candidate=label.clone();
        if !node.labels.insert(candidate.to_uppercase()){
            require(self.options.conflict==0,"副本名称重名，请选择自动编号或其他布局")?;
            let suffix=node.suffixes.entry(label.to_uppercase()).or_insert(2);
            let (stem,extension)=if directory{(label.as_str(),"")}else{label.rsplit_once('.').filter(|(s,_)|!s.is_empty())
                .map(|(stem,_)|(stem,&label[stem.len()..])).unwrap_or((&label,""))};
            loop{
                candidate=format!("{stem}~{}{extension}",*suffix);
                *suffix=suffix.checked_add(1).ok_or("副本编号溢出")?;
                if node.labels.insert(candidate.to_uppercase()){break;}
            }
        }
        require(self.nodes.len()<200000&&key.len()+candidate.len()<=32*1024*1024-self.bytes,"副本目录结构超过预算")?;
        self.bytes+=key.len()+candidate.len();
        let index=self.nodes.len();
        self.nodes[parent].sources.insert(key,index);
        self.nodes.push(Node{label:candidate,directory,..Default::default()});Ok(index)
    }
    fn append(&mut self,parent:&mut usize,parts:&mut Vec<String>,key:String,raw:&str,directory:bool)->Result<()>{
        *parent=self.child(*parent,key,raw,directory)?;
        parts.push(self.nodes[*parent].label.clone());Ok(())
    }
    pub fn add(&mut self,row:&Value,path:&Path)->Result<String>{
        let directory=row["isDirectory"]==true;
        let a=&row["archiveMember"];let m=&row["mailAttachment"];
        require(a.is_null()||m.is_null(),"内部成员身份冲突")?;
        let contained=!a.is_null()||!m.is_null();
        require(!directory||!contained,"目录不能含内部成员身份")?;
        let index=self.roots.iter().enumerate().filter(|(_,root)|path.starts_with(root)).max_by_key(|(_,root)|root.components().count())
            .map(|(i,_)|i).ok_or("结果不属于原查找位置")?;
        let mut parts=vec!["files".to_owned()];let mut parent=0;
        if self.options.layout==3{
            let raw=field(row,"name")?.rsplit(['\\','/']).next().unwrap_or("");
            self.append(&mut parent,&mut parts,format!("item:{}",field(row,"id")?),raw,directory)?;
        }else{
            require(matches!(self.options.layout,1|2),"副本布局无效")?;
            let root=self.common.clone().unwrap_or_else(||self.roots[index].clone());
            let leaf=root.file_name().and_then(|s|s.to_str()).unwrap_or("磁盘");
            let label=if self.common.is_some(){leaf.to_owned()}else{format!("来源{:02}_{leaf}",index+1)};
            self.append(&mut parent,&mut parts,if self.common.is_some(){"common".into()}else{format!("root:{index}")},&label,true)?;
            let relative=path.strip_prefix(&root)?;
            let components=relative.components().map(|c|match c{Component::Normal(s)=>s.to_str().ok_or("来源编码无效"),_=>Err("来源层级无效")}).collect::<std::result::Result<Vec<_>,_>>()?;
            require(components.len()<=128,"来源目录层级过深")?;
            let parents=if directory{components.len()}else{components.len().saturating_sub(1)};
            for part in &components[..parents]{
                self.append(&mut parent,&mut parts,format!("path:{part}"),part,true)?;
            }
            if contained{
                let container=path.file_name().and_then(|s|s.to_str()).ok_or("容器名称无效")?;
                let label=format!("{container}_{}",if a.is_null(){"附件"}else{"内部文件"});
                self.append(&mut parent,&mut parts,format!("contained:{container}:{}",a.is_null()),&label,true)?;
                let opaque=if a.is_null(){field(m,"name")?}else{field(a,"entryName")?};
                let segments=opaque.split(['\\','/']).collect::<Vec<_>>();
                require(!opaque.is_empty()&&segments.len()<=128,"内部成员层级无效")?;
                for part in &segments[..segments.len()-1]{
                    self.append(&mut parent,&mut parts,format!("opaque:{part}"),part,true)?;
                }
                self.append(&mut parent,&mut parts,format!("member:{}",field(row,"id")?),segments.last().unwrap(),false)?;
            }else if !directory{
                let leaf=components.last().ok_or("文件不能与来源目录相同")?;
                self.append(&mut parent,&mut parts,format!("path:{leaf}"),leaf,false)?;
            }
        }
        require(!self.nodes[parent].written,"副本范围包含重复路径身份")?;
        self.nodes[parent].written=true;
        let name=parts.join("/");
        require(name.len()<=1024&&safe_relative(&name),"副本路径过长，请缩小范围或选择平铺")?;
        Ok(name)
    }
}

#[cfg(test)]mod tests{
    use super::*;
    #[test]
    fn copy_folder_name_obeys_windows_names_and_utf16_budget() {
        for rejected in ["", " ", " 甲", "甲 ", "甲.", "甲/乙", "甲\\乙", "C:甲", "COM¹.txt", "CLOCK$ .txt", "隐\u{ad}名"] {
            assert!(validate_folder_name(rejected).is_err(), "accepted {rejected:?}");
        }
        assert!(validate_folder_name("合法副本.2026").is_ok());
        let exact = "😀".repeat(40);
        assert!(validate_folder_name(&exact).is_ok());
        let excess = format!("{exact}甲");
        assert!(validate_folder_name(&excess).is_err());
        assert_eq!(limit_folder_name(&excess), exact);
        let split = format!("{}😀", "甲".repeat(79));
        assert_eq!(limit_folder_name(&split).encode_utf16().count(), 79);
    }
    #[test]fn nested_source_names_are_stable_and_opaque(){
        let roots=vec![PathBuf::from(r"D:\source"),PathBuf::from(r"D:\source\nested")];
        let mut names=Names::new(&roots,Options::parse(1,0,0,true).unwrap()).unwrap();
        let ordinary=json!({"id":"x","name":"box.zip","isDirectory":false});
        assert_eq!(names.add(&ordinary,Path::new(r"D:\source\nested\box.zip")).unwrap(),"files/来源02_nested/box.zip");
        let member=json!({"id":"m","name":"NUL.txt","archiveMember":{"entryName":"../../NUL.txt"}});
        assert_eq!(names.add(&member,Path::new(r"D:\source\nested\box.zip")).unwrap(),"files/来源02_nested/box.zip_内部文件/_/_/_NUL.txt");
        let dir=json!({"id":"d","name":"nested","isDirectory":true});
        assert_eq!(names.add(&dir,&roots[1]).unwrap(),"files/来源02_nested");
        assert!(names.add(&dir,&roots[1]).is_err());
        assert!(Names::new(&[PathBuf::from(r"C:\a"),PathBuf::from(r"D:\b")],Options::parse(2,0,0,false).unwrap()).is_err());
    }
    #[test]fn flat_conflicts_and_common_directory(){
        let roots=vec![PathBuf::from(r"D:\source\a"),PathBuf::from(r"D:\source\b")];
        let row=|id,name|json!({"id":id,"name":name});
        let mut flat=Names::new(&roots,Options::parse(3,0,0,false).unwrap()).unwrap();
        assert_eq!(flat.add(&row("a","X.txt"),&roots[0].join("X.txt")).unwrap(),"files/X.txt");
        assert_eq!(flat.add(&row("b","x.txt"),&roots[1].join("x.txt")).unwrap(),"files/x~2.txt");
        let mut strict=Names::new(&roots,Options::parse(3,1,0,false).unwrap()).unwrap();
        strict.add(&row("a","X.txt"),&roots[0].join("X.txt")).unwrap();
        assert!(strict.add(&row("b","x.txt"),&roots[1].join("x.txt")).is_err());
        let mut common=Names::new(&roots,Options::parse(2,0,0,false).unwrap()).unwrap();
        assert_eq!(common.add(&row("a","X.txt"),&roots[0].join("X.txt")).unwrap(),"files/source/a/X.txt");
        assert!(safe_relative(&segment(&"😀".repeat(200)).unwrap()));
    }
}
