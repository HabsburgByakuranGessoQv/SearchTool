//! Shared body/name rule editor. The original JSON of other rule types is never
//! rebuilt from a partial UI model. The Host owns validation and CAS storage.
use serde_json::{json,Value};
use std::collections::BTreeSet;
use super::{evidence,post,Row,RuleValidationFocus,SearchWindow,Peer,Result,require,field,WordListEditorIssue,WordListEditorOutcome,WordListSourceSettings,WordListTrialResult};
use slint::{Model,ModelRc,VecModel};
use std::{io::Write,path::Path,sync::{Arc,atomic::{AtomicBool, Ordering}}};
use super::rule_source::{self,Codec,TextChanges};
use super::{result_export,search_scope::Policy};
use super::rule_wordlist_editor::{examples, trial, visual};
use super::{WordListExportRow, WordListSelectionPreview};

#[path = "rule_structure.rs"]
mod structure;
#[path = "rule_text_import.rs"]
pub(crate) mod text_import;
#[path = "rule_outline_search.rs"]
pub(super) mod outline;
#[path = "rule_tree.rs"]
pub(super) mod tree;
#[path = "rule_input_check.rs"]
mod input_check;
#[path = "rule_full_editor.rs"]
pub(super) mod full;
#[path = "temporary_name.rs"]
pub(super) mod temporary_name;

#[derive(Clone,Debug,PartialEq,Eq)]
pub(super) struct Form {
    pub scope:crate::scan_conditions::BodyScope,
    pub organization:Option<super::rule_organization::Inline>,
    pub patches:Vec<full::Patch>,
    pub key:String,pub name:String,pub words:String,pub match_case:bool,
    pub require_all:bool,pub whole_words:bool,
    pub argument:String,pub end:String,pub choice:String,pub separate:bool,
    pub name_case:bool,pub full_path:bool,
    pub pattern_start:bool,pub pattern_end:bool,pub hashes:[bool;4],
    pub across_lines:bool,
}
#[derive(Debug)]
pub(super) enum Action {
    ResolveConflict(String,bool,Form),
    SetHashSource(String,Value,Form),
    SetWordSource(String,String,bool,Value,Form),
    Load, New(String,bool), Select(String), Node(String,Form), CheckInputs(Form),
    Structure(i32,Form), Wrap(String,Form), Add(Form), Remove(Form), Save(Form, Option<String>), Discard, DiscardTo(String),
    EnableBody(bool,Form), Domain(bool,Form), AddName(Form), DisableName(Form), NewName, NewHash, FullRelation(String,String,String,Form), ChangeKind(String,Form), PatternPart(String,Form), FullPart(String,usize,String,Form),
    Import(ImportText),
    OpenSource { rule_id: String, kind: SourceKind },
    EditSource { changes: TextChanges, settings: WordListSourceSettings, operation: SourceOperation },
    TrialSourceRow(trial::Request),
    TrialExampleFile(trial::ExampleFileRequest),
    TrialExampleCollection(examples::Request),
    VisualSourceRow(visual::Request),
    ReadLegacySourceSettings(std::path::PathBuf),
    CancelSource,
    PreviewSourceSelection(SourceSelection),
    SaveSourceSelection(i32, std::path::PathBuf),
    OpenTextExport(i32, String), SaveTextExport(i32, String, std::path::PathBuf),
    Blank { save: Option<Form>, discard: bool },
    CopySaved { id: String, save: Option<Form>, discard: bool },
    DeleteSaved(String),
}

#[derive(Clone, Copy, Debug)]
pub(super) enum SourceKind { Name, Content }

impl SourceKind {
    fn protocol_name(self) -> &'static str {
        match self { Self::Name => "Name", Self::Content => "Content" }
    }
}

#[derive(Debug)]
pub(super) enum SourceOperation {
    Check(Arc<AtomicBool>),
    CheckPaste { revision: i32, cancel: Arc<AtomicBool> },
    CheckReplace { revision: i32, cancel: Arc<AtomicBool> },
    Save,
}

#[derive(Debug)]
pub(super) struct SourceSelection {
    pub revision: i32,
    pub lines: Vec<usize>,
    pub changes: TextChanges,
    pub settings: WordListSourceSettings,
    pub cancel: Arc<AtomicBool>,
}

#[derive(Debug)]
struct UnconfirmedRuleWrite(String);

impl std::fmt::Display for UnconfirmedRuleWrite {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result { f.write_str(&self.0) }
}

impl std::error::Error for UnconfirmedRuleWrite {}

fn source_reply(weak: &slint::Weak<SearchWindow>, outcome: WordListEditorOutcome, message: String, issues: Vec<(i32,Option<usize>,i32,String)>) {
    post(weak, move |ui| {
        let model = issues.into_iter().map(|(line,column,span,reason)| WordListEditorIssue {line,column:column.and_then(|n|i32::try_from(n).ok()).unwrap_or(0),span,reason:reason.into()}).collect::<Vec<_>>();
        ui.invoke_rule_source_reply(outcome, message.into(), ModelRc::new(VecModel::from(model)));
    });
}
impl Action {
    pub(super) fn edits_current_draft(&self) -> bool {
        matches!(self, Self::CheckInputs(..) | Self::Node(..) | Self::Structure(..) | Self::Wrap(..) | Self::Add(..) | Self::Remove(..) |
            Self::EnableBody(..) | Self::Domain(..) | Self::AddName(..) | Self::DisableName(..) | Self::FullRelation(..) | Self::ChangeKind(..) | Self::PatternPart(..) | Self::FullPart(..) | Self::SetHashSource(..) | Self::SetWordSource(..))
    }
}
#[derive(Debug)]
pub(super) struct ImportText {
    pub name: String,
    pub input: String,
    pub is_name: bool,
    pub all: bool,
    pub from_file: bool,
    pub encoding: String,
    pub wildcards: bool,
    pub normalize_quotes: bool,
}
#[derive(Clone,Copy,Debug,PartialEq,Eq)]
enum Domain{Body,Name}
impl Domain{
    // The WPF editor counts from zero. Keep the reader's separate display limit.
    fn edit_levels(self)->usize{if self==Self::Name{8}else{9}}
    fn limits(self)->(usize,usize){if self==Self::Name{(768,8)}else{(2048,64)}}
    fn leaf(self)->&'static str{if self==Self::Name{"Contains"}else{"Words"}}
}
#[derive(Clone,Copy)]
struct InvalidRuleInput {
    domain: Domain,
    node: u64,
    focus: RuleValidationFocus,
}
#[derive(Debug)]
struct TrialInputError {
    message: String,
    focus: RuleValidationFocus,
    reveal_node: bool,
}
impl std::fmt::Display for TrialInputError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result { f.write_str(&self.message) }
}
impl std::error::Error for TrialInputError {}
use super::temporary_sources::{self, ALGORITHMS as HASH_ALGORITHMS};
fn hash_flags(v:&Value)->[bool;4]{HASH_ALGORITHMS.map(|(a,_)|v["fileHash"]["algorithms"].as_array().is_some_and(|xs|xs.iter().any(|x|x==a)))}
fn direct_hash(v:&Value)->bool{
    let Some(o)=v.as_object()else{return false;};
    o.keys().all(|k|matches!(k.as_str(),"algorithms"|"values"|"source"|"reference"|"snapshot"))&&
        v["source"]=="Values"&&v["reference"].is_null()&&v["snapshot"].is_null()&&
        v["algorithms"].as_array().is_some_and(|a|!a.is_empty()&&a.len()<=4&&a.iter().all(|x|HASH_ALGORITHMS.iter().any(|(k,_)|x==*k)))&&
        v["values"].as_array().is_some_and(|a|a.iter().all(|x|x.as_str().is_some_and(|s|!s.contains(['\r','\n']))))
}
fn pattern_parts(v:&Value)->bool{
    v["parts"].as_array().is_some_and(|a|!a.is_empty()&&a.len()<=64&&a.iter().all(|p|
        p.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"type"|"text")))&&
        p["text"].as_str().is_some_and(|s|match p["type"].as_str(){
            Some("Text")=>!s.is_empty()&&!s.contains(['\r','\n','\0']),
            Some("AnyText"|"OneCharacter"|"LegacyCharacter"|"LegacyWordStart"|"LegacyWordEnd")=>s.is_empty(),
            _=>false
        })) && a.iter().any(|p| !matches!(p["type"].as_str(),Some("LegacyWordStart"|"LegacyWordEnd"))))
}
const VISUAL_KINDS:[(&str,&str);8]=[("Literal","固定文字"),("Digit","数字 0–9"),("LatinLetter","英文字母"),("LatinOrDigit","英文字母或数字"),("HorizontalSpace","空格或制表符"),("Character","任意非换行字符"),("LineBreak","换行"),("DecimalDigit","多语言数字")];
fn name_part_label(kind:&str)->&'static str{
    match kind{
        "Text"=>"文字","AnyText"=>"任意长度","OneCharacter"=>"一个字符",
        "LegacyCharacter"=>"一个字符位置","LegacyWordStart"=>"词语开头","LegacyWordEnd"=>"词语结尾",
        _=>"请选择片段",
    }
}
fn visual_label(kind:&str)->&str{VISUAL_KINDS.iter().find(|(k,_)|*k==kind).map(|(_,label)|*label).unwrap_or("原有片段")}
fn visual_part(kind:&str,text:&str)->Value{json!({"kind":kind,"text":text,"minimum":1,"maximum":1})}
fn visual_shape(v:&Value)->bool{
    v.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"acrossLines"|"parts")))&&
        v["acrossLines"].is_boolean()&&v["parts"].as_array().is_some_and(|a|!a.is_empty()&&a.len()<=12&&a.iter().all(|p|
            p.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"kind"|"text"|"minimum"|"maximum")))&&
            p["kind"].as_str().is_some_and(|k|VISUAL_KINDS.iter().any(|(v,_)|*v==k))&&p["text"].is_string()&&p["minimum"].is_u64()&&p["maximum"].is_u64()))
}
fn visual_count(text:&str)->std::result::Result<u64,()> {
    if text.len()>2 || !text.bytes().all(|b|b.is_ascii_digit()){return Err(());}
    text.parse().map_err(|_|())
}
fn validate_visual(v:&Value)->Result<()>{
    require(visual_shape(v),"正文样式片段无效")?;
    let mut width=0u64;let mut required=false;
    for p in v["parts"].as_array().unwrap(){
        let kind=p["kind"].as_str().unwrap();let text=p["text"].as_str().unwrap();let min=p["minimum"].as_u64().unwrap();let max=p["maximum"].as_u64().unwrap();
        require(min<=max&&(1..=64).contains(&max),"片段数量须为0至64，最大值至少为1")?;
        let units=text.encode_utf16().count() as u64;
        require(if kind=="Literal"{(1..=256).contains(&units)&&!text.contains(['\r','\n','\0'])}else{text.is_empty()},"固定文字须为1至256个单行字符")?;
        require(kind!="LineBreak"||v["acrossLines"]==true,"换行片段须启用跨行匹配")?;
        width+=max*match kind{"Literal"=>units,"LineBreak"|"Character"=>2,_=>1};required|=min>0;
    }
    require(required&&width<=4096,"样式至少需要一个必填片段，最大宽度不得超过4096")
}
#[derive(Clone)]
struct Node { key:u64, original:Value, raw:String, argument:String,end:String,choice:String,separate:bool,children:Vec<Node>,domain:Domain,part:usize }
impl Node {
    fn name_part_count(&self)->usize{
        self.original["parts"].as_array().map_or(0,Vec::len)
            +self.children.iter().map(Self::name_part_count).sum::<usize>()
    }
    fn from_json(value:&Value,next:&mut u64,depth:usize,domain:Domain)->Result<Self>{
        require(depth<=domain.limits().1,"规则结构超过显示范围")?;
        let key=*next;*next+=1;
        let raw=if domain==Domain::Name&&value["type"]=="Pattern"{value["parts"][0]["text"].as_str().unwrap_or("").to_owned()}
            else if domain==Domain::Name{field(value,"text")?.to_owned()}
            else if value["type"]=="VisualPattern"{value["visualPattern"]["parts"][0]["text"].as_str().unwrap_or("").to_owned()}
            else if value["type"]=="FileHash"{value["fileHash"]["values"].as_array().into_iter().flatten().filter_map(Value::as_str).collect::<Vec<_>>().join("\n")}
            else if value["type"]=="FuzzyText"{field(&value["fuzzyText"],"text")?.to_owned()}
            else{value["words"].as_array().ok_or("缺少词语字段")?.iter()
                .map(|v|v.as_str().ok_or("无效词语")).collect::<std::result::Result<Vec<_>,_>>()?.join("\n")};
        let argument=if value["type"]=="Near"{value["maximumGap"].as_i64().map(|v|v.to_string()).unwrap_or_else(||"100".into())}
            else if value["type"]=="LineRange"{value["lineRange"]["first"].as_i64().map(|v|v.to_string()).unwrap_or_else(||"1".into())}
            else if value["type"]=="VisualPattern"{value["visualPattern"]["parts"][0]["minimum"].as_u64().unwrap_or(1).to_string()}else{String::new()};
        let end=if value["type"]=="VisualPattern"{value["visualPattern"]["parts"][0]["maximum"].as_u64().unwrap_or(1).to_string()}
            else{value["lineRange"]["last"].as_i64().map(|v|v.to_string()).unwrap_or_default()};
        let choice=value["fuzzyText"]["level"].as_str().unwrap_or("Similar").to_owned();
        let mut children=Vec::new();
        for child in value["children"].as_array().ok_or("缺少子条件字段")?{children.push(Self::from_json(child,next,depth+1,domain)?);}
        // Keep one copy of each node, not a quadratic chain of subtree clones.
        let mut original=Value::Object(value.as_object().ok_or("条件结构无效")?.iter().filter(|(k,_)|k.as_str()!="children").map(|(k,v)|(k.clone(),v.clone())).collect());
        original["children"]=json!([]);
        let node=Self{key,original,raw,argument,end,choice,separate:value["separateNearTerms"]==true,children,domain,part:0};
        require(node.node_count()<=domain.limits().0,"规则结构超过显示范围")?;
        Ok(node)
    }
    fn kind(&self)->&str{self.original["type"].as_str().unwrap_or("")}
    fn find(&self,key:u64)->Option<&Self>{if self.key==key{Some(self)}else{self.children.iter().find_map(|n|n.find(key))}}
    fn find_mut(&mut self,key:u64)->Option<&mut Self>{if self.key==key{Some(self)}else{self.children.iter_mut().find_map(|n|n.find_mut(key))}}
    fn remove(&mut self,key:u64)->bool{
        if let Some(i)=self.children.iter().position(|n|n.key==key){self.children.remove(i);true}
        else{self.children.iter_mut().any(|n|n.remove(key))}
    }
    fn parent(&self,key:u64)->Option<&Self>{
        if self.children.iter().any(|n|n.key==key){Some(self)}
        else{self.children.iter().find_map(|n|n.parent(key))}
    }
    fn node_count(&self)->usize{1+self.children.iter().map(Self::node_count).sum::<usize>()}
    fn depth(&self)->usize{1+self.children.iter().map(Self::depth).max().unwrap_or(0)}
    fn level(&self,key:u64)->Option<usize>{if self.key==key{Some(1)}else{self.children.iter().find_map(|n|n.level(key).map(|d|d+1))}}
    fn serialize(&self, depth: usize, budget: &mut usize) -> Result<Value> {
        self.serialize_located(depth,budget,&mut None)
    }
    fn serialize_located(&self,depth:usize,budget:&mut usize, invalid: &mut Option<InvalidRuleInput>)->Result<Value>{
        use RuleValidationFocus::{Argument, End, None as NoFocus, Text};
        let mut mark = |focus| *invalid = Some(InvalidRuleInput { domain:self.domain, node:self.key, focus });
        mark(NoFocus);
        require(depth<=self.domain.limits().1,"条件嵌套超过限制")?;
        *budget+=1;require(*budget<=self.domain.limits().0,"条件数超过限制")?;
        let mut v=self.original.clone();
        if self.domain==Domain::Name{
            require(self.children.len()<=64,"名称组最多64项")?;
            match self.kind(){
                "Contains"|"StartsWith"|"EndsWith"|"Equals"=>{
                    mark(Text);
                    require(!self.raw.is_empty()&&self.raw.encode_utf16().count()<=1024&&!self.raw.contains(['\r','\n','\0']),"请填写有效名称文字")?;
                    v["text"]=json!(self.raw);
                },
                "NoExtension"=>{},
                "Pattern"=>{
                    mark(Text);
                    require(self.children.is_empty()&&pattern_parts(&v),"请填写有效的名称组合片段")?;
                    require(v["parts"].as_array().unwrap().iter().all(|p|p["text"].as_str().unwrap().encode_utf16().count()<=1024),"名称文字片段过长")?;
                },
                "All"|"Any"|"Not"=>require(!self.children.is_empty()&&(self.kind()!="Not"||self.children.len()==1),"名称组不能为空，NOT 只能有一项")?,
                "WordList"=>require(self.children.is_empty() && v["wordList"]["path"].as_str().is_some_and(|name| !name.is_empty()), "请选择本地词表")?,
                _=>return Err("当前名称条件不支持编辑".into()),
            }
        }else if self.kind()=="VisualPattern"{
            require(self.children.is_empty(),"正文样式不能含子条件")?;
            mark(Argument);
            let min=visual_count(&self.argument).map_err(|_|"最少次数应为0至64的整数")?;
            require(min<=64,"最少次数应为0至64的整数")?;
            mark(End);
            let max=visual_count(&self.end).map_err(|_|"最多次数应为1至64的整数")?;
            require((1..=64).contains(&max) && min<=max,"请检查最少和最多次数")?;
            let part=v["visualPattern"]["parts"].get_mut(self.part).ok_or("正文样式片段无效")?;
            part["minimum"]=json!(min);
            part["maximum"]=json!(max);
            mark(NoFocus);
            validate_visual(&v["visualPattern"])?;
        }else if self.kind()=="WordList" || (self.kind()=="FileHash" && v["fileHash"]["source"]!="Values") {
            require((depth==1 || self.kind()=="WordList") && self.children.is_empty(),"文件校验须在根条件，词表不能含子项")?;
            let source = temporary_sources::Source::read(&v)?;
            let scope = super::scan_conditions::BodyScope::read(&v)?;
            v=rule_condition_from_temporary(scope.apply(source.condition(v["requireAll"]==true,v["wholeWords"]==true))?)?;
        }else if self.kind()=="FileHash"{
            require(depth==1&&self.children.is_empty()&&direct_hash(&v["fileHash"]),"文件校验必须独立且使用直接填写的校验值")?;
            mark(Text);
            v["fileHash"]["values"]=json!(temporary_sources::hash_values(&self.raw,hash_flags(&v))?);
        }else if self.kind()=="Words"{
            mark(Text);
            let words:Vec<_>=self.raw.lines().filter(|s|!s.trim().is_empty()).collect();
            require(!words.is_empty()&&words.len()<=4096&&words.iter().all(|w|w.encode_utf16().count()<=4096),"请填写有效词语，每行一个")?;
            v["words"]=json!(words);
        }else if self.kind()=="Near"{
            mark(Text);
            let words:Vec<_>=self.raw.split('\n').map(|s|s.strip_suffix('\r').unwrap_or(s)).collect();
            require(words.len()==2&&words.iter().all(|w|!w.is_empty()&&w.encode_utf16().count()<=4096&&!w.contains(['\r','\0'])),"词距需要两段非空单行文字")?;
            mark(Argument);
            let gap=self.argument.parse::<i32>().map_err(|_|"词距应为0至32768的整数")?;
            require((0..=32768).contains(&gap),"词距应为0至32768")?;
            v["words"]=json!(words);v["maximumGap"]=json!(gap);
            if self.separate{v["separateNearTerms"]=json!(true);}else{v.as_object_mut().unwrap().remove("separateNearTerms");}
        }else if self.kind()=="FuzzyText"{
            mark(Text);
            require(!self.raw.trim().is_empty()&&self.raw.chars().count()<=128&&!self.raw.contains('\0')&&matches!(self.choice.as_str(),"VerySimilar"|"Similar"|"Approximate"),"请填写1至128个有效字符及相似程度")?;
            v["fuzzyText"]=json!({"text":self.raw,"level":self.choice});
        }else if self.kind()=="LineRange"{
            require(self.children.len()==1,"限定正文行只能包含一组条件")?;
            mark(Argument);
            let first=self.argument.parse::<i32>().map_err(|_|"起始行无效")?;
            require(first>=1,"行范围无效")?;
            mark(End);
            let last=if self.end.trim().is_empty(){None}else{Some(self.end.parse::<i32>().map_err(|_|"结束行无效")?)};
            require(last.is_none_or(|n|n>=first),"行范围无效")?;
            v["lineRange"]=json!({"first":first,"last":last});
        }else if matches!(self.kind(),"All"|"Any"|"Not"){
            require(!self.children.is_empty()&&(self.kind()!="Not"||self.children.len()==1),"条件组必须含有效子条件；NOT 只能有一项")?;
        }
        v["children"]=json!(self.children.iter().map(|n|n.serialize_located(depth+1,budget,invalid)).collect::<Result<Vec<_>>>()?);
        Ok(v)
    }
    fn rows(&self,depth:i32,structure:&mut Vec<Row>){
        let kind=match self.kind(){"All"=>"AND","Any"=>"OR","Not"=>"NOT","Words"=>"词语","Near"=>"词距","FuzzyText"=>"近似文字","LineRange"=>"限定正文行",
            "Contains"=>"包含","StartsWith"=>"开头是","EndsWith"=>"结尾是","Equals"=>"完全相同","NoExtension"=>"无扩展名","Pattern"=>"组合名称","VisualPattern"=>"正文样式","FileHash"=>"文件校验","WordList"=>"词表","LegacyMatchedRows"=>"按词表行匹配",other=>other};
        let detail=if self.kind()=="Words"{format!("{} · {}",if self.original["requireAll"]==true{"全部满足"}else{"任一满足"},self.raw.lines().take(3).collect::<Vec<_>>().join(" · "))}
            else if self.kind()=="Near"{format!("最大距离 {} · {}",self.argument,self.raw.replace('\n'," / "))}
            else if self.kind()=="FuzzyText"{self.raw.clone()}
            else if self.kind()=="LineRange"{format!("第 {} 行至 {}",self.argument,if self.end.is_empty(){"末尾"}else{&self.end})}
            else if self.kind()=="Pattern"{format!("{} 个片段",self.original["parts"].as_array().map_or(0,Vec::len))}
            else if self.kind()=="VisualPattern"{format!("{} 个片段",self.original["visualPattern"]["parts"].as_array().map_or(0,Vec::len))}
            else if self.kind()=="FileHash"{format!("{} 个校验值",self.raw.lines().filter(|s|!s.trim().is_empty()).count())}
            else if self.domain==Domain::Name&&!matches!(self.kind(),"All"|"Any"|"Not"){self.raw.clone()}
            else{format!("{} 个子条件",self.children.len())};
        let title=format!("{}{}",if depth<=0{"".into()}else{"  ".repeat(depth.min(12) as usize)},kind);
        let row=Row{key:self.key.to_string().into(),name:title.into(),detail:detail.clone().into(),badge:kind.into()};
        structure.push(row);
        if self.kind()!="LegacyMatchedRows"{for child in &self.children{child.rows(depth+1,structure);}}
    }
}
fn condition(kind:&str,words:Vec<String>)->Value{
    json!({"type":kind,"words":words,"children":[],"requireAll":false,"wholeWords":false,"wordList":null,"wordListSource":null})
}
fn rule_condition_from_temporary(mut content: Value) -> Result<Value> {
    // Scan drafts omit defaults that the rule save acknowledgement always serializes.
    let mut full = condition(field(&content, "type")?, vec![]);
    let fields = full.as_object_mut().expect("rule condition object");
    fields.append(content.as_object_mut().ok_or("临时条件结构无效")?);
    if let Some(hash) = fields.get_mut("fileHash").and_then(Value::as_object_mut) {
        hash.entry("reference").or_insert(Value::Null);
        hash.entry("snapshot").or_insert(Value::Null);
    }
    Ok(full)
}
fn name_condition(kind:&str,text:&str)->Value{
    json!({"type":kind,"text":text,"parts":[],"children":[],"fromStart":false,"toEnd":false,"wholeWords":false,"wordList":null,"wordListSource":null})
}
fn make_node(key:u64,kind:&str,domain:Domain)->Node{
    let mut original=if domain==Domain::Name{name_condition(kind,"")}else{condition(kind,vec![])};
    if kind=="FileHash"{original["fileHash"]=json!({"algorithms":["Sha256"],"values":[],"source":"Values","reference":null,"snapshot":null});}
    if kind=="VisualPattern"{original["visualPattern"]=json!({"acrossLines":false,"parts":[visual_part("Literal","")]});}
    Node{key,original,raw:String::new(),argument:if kind=="Near"{"100".into()}else if matches!(kind,"LineRange"|"VisualPattern"){"1".into()}else{String::new()},end:if kind=="VisualPattern"{"1".into()}else{String::new()},choice:"Similar".into(),separate:false,children:vec![],domain,part:0}
}
// Deny unknown/extended semantics rather than silently projecting them into
// ordinary text. Whole unsupported rules stay in the snapshot unchanged.
fn editable_hash_reference(v:&Value)->bool{
    let hash=&v["fileHash"];
    matches!(hash["source"].as_str(),Some("SampleFile"|"ListFile")) && hash["snapshot"].is_null()
        && hash.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"algorithms"|"values"|"source"|"reference"|"snapshot")))
        && hash["reference"].as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"path"|"encoding"|"matchWholeName"|"previewSha256")))
        && temporary_sources::Source::read(v).is_ok()
}
fn editable_condition(v:&Value)->bool{
    let Some(o)=v.as_object() else{return false;};
    if o.keys().any(|k|!matches!(k.as_str(),"type"|"words"|"children"|"requireAll"|"wholeWords"|"wordList"|"wordListSource"|"maximumGap"|"separateNearTerms"|"fuzzyText"|"lineRange"|"fileHash"|"visualPattern"))||
        (v["type"]!="WordList" && !v["wordList"].is_null())||!v["wordListSource"].is_null(){return false;}
    let Some(children)=v["children"].as_array()else{return false;};
    let Some(words)=v["words"].as_array()else{return false;};
    if v["type"]!="FileHash"&&!v["fileHash"].is_null(){return false;}
    if v["type"]!="VisualPattern"&&!v["visualPattern"].is_null(){return false;}
    match v["type"].as_str(){
        Some("WordList")=>children.is_empty() && words.is_empty() &&
            v["wordList"].as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"path"|"encoding"|"matchWholeName"|"previewSha256"))) &&
            ["maximumGap","fuzzyText","lineRange"].iter().all(|k|v[*k].is_null()) && v["separateNearTerms"]!=true &&
            temporary_sources::Source::read(v).is_ok(),
        Some("VisualPattern")=>children.is_empty()&&words.is_empty()&&v["requireAll"]==false&&v["wholeWords"]==false&&visual_shape(&v["visualPattern"]),
        Some("FileHash")=>children.is_empty()&&words.is_empty()&&v["requireAll"]==false&&v["wholeWords"]==false&&
            (direct_hash(&v["fileHash"]) || editable_hash_reference(v)),
        Some("Words")=>children.is_empty()&&words.iter().all(|w|w.as_str().is_some_and(|s|!s.trim().is_empty()&&!s.contains(['\r','\n']))),
        Some("All"|"Any"|"Not")=>words.is_empty()&&!children.is_empty()&&
            (v["type"]!="Not"||children.len()==1)&&children.iter().all(editable_condition),
        Some("Near")=>children.is_empty()&&words.len()==2&&v["maximumGap"].as_i64().is_some_and(|g|(0..=32768).contains(&g)),
        Some("FuzzyText")=>children.is_empty()&&words.is_empty()&&v["fuzzyText"].as_object().is_some_and(|f|f.keys().all(|k|matches!(k.as_str(),"text"|"level"))),
        Some("LineRange")=>words.is_empty()&&children.len()==1&&children.iter().all(editable_condition),
        _=>false
    }
}
fn editable_name(v:&Value)->bool{
    if !v.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"type"|"text"|"parts"|"children"|"fromStart"|"toEnd"|"wholeWords"|"wordList"|"wordListSource")))||
        (v["type"]!="WordList" && !v["wordList"].is_null())||!v["wordListSource"].is_null(){return false;}
    let Some(children)=v["children"].as_array()else{return false;};
    if v["type"]=="WordList" {
        return children.is_empty() && v["text"]=="" && v["parts"].as_array().is_some_and(Vec::is_empty) &&
            v["fromStart"]==false && v["toEnd"]==false && v["wholeWords"]==false &&
            v["wordList"]["matchWholeName"].is_boolean() &&
            v["wordList"].as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"path"|"encoding"|"matchWholeName"|"previewSha256"))) &&
            temporary_sources::Source::read(v).is_ok();
    }
    if v["type"]=="Pattern" {
        return children.is_empty() && v["text"] == "" && pattern_parts(v) &&
            v["parts"].as_array().is_some_and(|parts| parts.iter().all(|part|
                matches!(part["type"].as_str(), Some("Text" | "AnyText" | "OneCharacter"))));
    }
    if v["fromStart"]==true||v["toEnd"]==true||!v["parts"].as_array().is_some_and(Vec::is_empty){return false;}
    match v["type"].as_str(){
        Some("Contains"|"StartsWith"|"EndsWith"|"Equals"|"NoExtension")=>children.is_empty(),
        Some("All"|"Any"|"Not")=>!children.is_empty()&&(v["type"]!="Not"||children.len()==1)&&children.iter().all(editable_name),
        _=>false,
    }
}
fn without_scope(body:&Value)->Value{
    let mut body=body.clone();
    if let Some(map)=body.as_object_mut(){
        for k in ["includeFileName","includeFolderPath","bodyLines","bodyLineByLine"]{map.remove(k);}
    }
    body
}
fn with_scope(body:&Value,scope:&crate::scan_conditions::BodyScope)->Result<Value>{
    let mut value=without_scope(body);
    if value["type"]=="FileHash"{return Ok(value);}
    if value["type"]=="LegacyMatchedRows" {
        require(!(scope.per_line || scope.limit_lines) || !(scope.file_name || scope.folder),
            "逐行判断或限定正文行时，请先取消同时查文件名和所在文件夹。")?;
    }
    if scope.per_line{value["bodyLineByLine"]=json!(true);}
    if scope.limit_lines{value["bodyLines"]=scope.line_range()?;}
    if !scope.per_line && !scope.limit_lines && !matches!(value["type"].as_str(),Some("Near"|"LineRange"|"VisualPattern")){
        if scope.file_name{value["includeFileName"]=json!(true);}
        if scope.folder{value["includeFolderPath"]=json!(true);}
    }
    Ok(value)
}
fn text_sources(rule:&Value)->bool{
    ["bodyTextSource","nameTextSource"].iter().any(|&key|rule[key].is_object())
}
fn detach_changed_sources(original:&Value,rule:&mut Value){
    if original["nameTextSource"].is_object() && original["nameCondition"]!=rule["nameCondition"]{
        rule.as_object_mut().unwrap().remove("nameTextSource");
    }
    if original["bodyTextSource"].is_object(){
        let body_key=|r:&Value|without_scope(&r["condition"]);
        if rule["nameOnly"]==true || body_key(original)!=body_key(rule){
            rule.as_object_mut().unwrap().remove("bodyTextSource");
        }
    }
}
fn confirm_text_loss(weak:&slint::Weak<SearchWindow>,before:&Value,after:&Value,form:Form,copy:bool)->bool{
    if !["bodyTextSource","nameTextSource"].iter().any(|&key|before[key].is_object() && after[key].is_null()){return true;}
    let (send,answer)=std::sync::mpsc::sync_channel(1);
    let id=before["id"].as_str().unwrap_or_default().to_owned();
    post(weak,move|ui|{
        let valid=||ui.get_rule_id()==id.as_str() && crate::rule_form(&ui)==form;
        use slint::ComponentHandle;
        let (title,question)=if copy{("复制当前编辑","当前条件已修改，复制后的规则不能再原样导出之前的词表。仍要复制当前编辑？")}
            else{("保存规则集","条件已修改，原词表无法再用于原样导出。是否保存条件并移除对应原文？")};
        let yes=valid() && crate::desktop_shell::confirm_with_default_no(ui.window(),title,question).unwrap_or(false) && valid();
        let _=send.send(yes);
    });
    answer.recv().unwrap_or(false)
}
fn editable_body(body:&Value)->bool {
    let body=without_scope(body);
    if body["type"]!="LegacyMatchedRows" {return editable_condition(&body);}
    let mut next=1;
    Node::from_json(&body,&mut next,1,Domain::Body).is_ok_and(|root|input_check::legacy_rows(&root,1))
}
pub(super) fn editable(v:&Value)->bool{
    v.as_object().is_some_and(|o|o.keys().all(|k|matches!(k.as_str(),"id"|"name"|"condition"|"matchCase"|"nameCondition"|"nameScope"|"nameMatchCase"|"nameOnly"|"nameTextSource"|"bodyTextSource")))&&
        ["bodyTextSource","nameTextSource"].iter().all(|&key|v[key].is_null() ||
            (v[key]["wildcards"].is_boolean() && v[key]["requireAll"].is_boolean() && v[key]["normalizeQuotes"].is_boolean() &&
            v[key]["sha256"].as_str().is_some_and(|s|s.len()==64) && v[key]["base64"].is_string()))&&
        editable_body(&v["condition"])&&(v["nameCondition"].is_null()||editable_name(&v["nameCondition"]))
}
pub(super) fn snapshot(v:Value)->Result<(String,Vec<Value>)>{
    let token=field(&v,"token")?;
    require(token.len()==64&&token.bytes().all(|c|c.is_ascii_digit()||(b'A'..=b'F').contains(&c)),"规则版本无效")?;
    let rules=v["rules"].as_array().ok_or("规则列表无效")?;
    require(rules.len()<=1000,"规则数量超过限制")?;
    let mut ids=BTreeSet::new();
    for r in rules{require(ids.insert(field(r,"id")?)&&!field(r,"name")?.trim().is_empty()&&r["condition"].is_object(),"规则标识或结构无效")?;}
    Ok((token.to_owned(),rules.clone()))
}
pub(super) fn same_rules(a:&[Value],b:&[Value])->bool{
    if a.len()!=b.len(){return false;}
    let mut by_id=std::collections::HashMap::with_capacity(b.len());
    for value in b{
        let Some(id)=value["id"].as_str()else{return false;};
        if by_id.insert(id,value).is_some(){return false;}
    }
    a.iter().all(|v|v["id"].as_str().and_then(|id|by_id.remove(id)).is_some_and(|other|other==v))
}

pub(super) fn for_execution(mut rule: Value) -> Result<Value> {
    // RuleSet.ForExecution leaves the rule condition and discards editor-only text.
    let object = rule.as_object_mut().ok_or("规则结构无效")?;
    object.remove("bodyTextSource");
    object.remove("nameTextSource");
    Ok(rule)
}
// Execution selection is separate from the editor's active draft.
// Fetch the current catalog at opening and compare it again at start.
pub(super) struct Joint{token:String,rules:Vec<Value>,chosen:BTreeSet<String>,disabled:BTreeSet<String>}
impl Joint{
    pub fn from_snapshot(value:Value)->Result<Self>{
        let (token,rules)=snapshot(value)?;
        Ok(Self{token,rules,chosen:BTreeSet::new(),disabled:BTreeSet::new()})
    }
    pub fn restrict(&mut self,data:&Path)->Result<()>{
        let entries=super::rule_organization::load(data)?;
        self.disabled=entries.into_iter().filter_map(|(id,v)|(!v.enabled).then_some(id)).collect();
        Ok(())
    }
    pub fn set(&mut self,id:&str,checked:bool)->Result<()>{
        require(self.rules.iter().any(|r|r["id"]==id)&&!self.disabled.contains(id),"联合规则已不存在或停用")?;
        if checked{
            require(self.chosen.contains(id)||self.chosen.len()<64,"最多选择64组条件（含临时正文）")?;
            self.chosen.insert(id.to_owned());
        }else{self.chosen.remove(id);}
        Ok(())
    }
    pub fn rows(&self)->Vec<super::ChoiceRow>{
        self.rules.iter().filter(|r|r["id"].as_str().is_some_and(|id|!self.disabled.contains(id))).map(|r|{
            let id=r["id"].as_str().unwrap_or("");
            super::ChoiceRow{key:id.into(),name:r["name"].as_str().unwrap_or("").into(),
                detail:if r["nameOnly"]==true{"名称专用规则".into()}else{"已保存规则".into()},
                badge:"".into(),checked:self.chosen.contains(id)}
        }).collect()
    }
    pub fn count(&self)->usize{self.chosen.len()}
    pub fn confirmed(&self,latest:Value)->Result<Vec<Value>>{
        let (token,rules)=snapshot(latest)?;
        require(token==self.token&&same_rules(&rules,&self.rules),"规则已变化，请重新打开联合规则选择")?;
        require(!self.chosen.is_empty(),"请至少选择一个已保存规则")?;
        // Keep the originally displayed order, which also establishes
        // the Host's root/bit order for historical evidence.
        let mut result=Vec::new();
        for rule in &self.rules{
            if self.chosen.contains(field(rule,"id")?){
                result.push(for_execution(rule.clone())?);
            }
        }
        require(result.len()==self.chosen.len(),"所选规则身份不完整")?;Ok(result)
    }
}
#[derive(Clone)]
struct Draft{
    scope:crate::scan_conditions::BodyScope,
    reference_pending:bool,
    check:Option<input_check::Check>,
    edits:[structure::History;2],
    original:Value,root:Node,name_root:Option<Node>,disabled_name:Option<Node>,domain:Domain,
    name:String,case:bool,name_case:bool,full_path:bool,name_only:bool,
    selected:u64,body_selected:u64,name_selected:Option<u64>,
    next:u64,editable:bool,dirty:bool,
    copied_organization: Option<super::rule_organization::Info>,
}
impl Draft{
    fn open(value:Value,dirty:bool)->Result<Self>{
        let scope=crate::scan_conditions::BodyScope::read(&value["condition"])?;
        let mut next=1;let root=Node::from_json(&without_scope(&value["condition"]),&mut next,1,Domain::Body)?;
        let name_root=if value["nameCondition"].is_null(){None}else{Some(Node::from_json(&value["nameCondition"],&mut next,1,Domain::Name)?)};
        let body_selected=root.key;let name_selected=name_root.as_ref().map(|n|n.key);
        let name_only=value["nameOnly"]==true;
        let domain=if name_only{Domain::Name}else{Domain::Body};
        let selected=if name_only{name_selected.ok_or("仅名称规则缺少名称条件")?}else{body_selected};
        Ok(Self{name:field(&value,"name")?.into(),case:value["matchCase"]==true,
            name_case:value["nameMatchCase"]==true,full_path:value["nameScope"]=="FullPath",name_only,domain,selected,body_selected,name_selected,
            scope,reference_pending:false,check:None,edits:Default::default(),editable:editable(&value) && ["nameTextSource","bodyTextSource"].iter().all(|&key|
                value[key].is_null() || rule_source::source_bytes(&value[key]).is_ok()),original:value,root,name_root,disabled_name:None,next,dirty,copied_organization:None})
    }
    fn active(&self)->&Node{if self.domain==Domain::Name{self.name_root.as_ref().expect("name domain requires root")}else{&self.root}}
    fn active_mut(&mut self)->&mut Node{if self.domain==Domain::Name{self.name_root.as_mut().expect("name domain requires root")}else{&mut self.root}}
    fn select(&mut self,key:u64){self.selected=key;if self.domain==Domain::Name{self.name_selected=Some(key);}else{self.body_selected=key;}}
    fn domain(&mut self,domain:Domain)->Result<()>{
        if domain==Domain::Name{self.selected=self.name_root.as_ref().and(self.name_selected).ok_or("请先添加名称条件")?;}
        else{require(!self.name_only,"仅名称规则不启用正文")?;self.selected=self.body_selected;}
        self.domain=domain;Ok(())
    }
    fn apply_current(&mut self,f:Form,inspect:bool)->Result<()>{
        require(self.editable,"该规则含专用条件或来源，当前只读")?;
        require(f.key==self.selected.to_string(),"条件选择已变化")?;
        let visual_range=if self.active().find(self.selected).is_some_and(|n|n.kind()=="VisualPattern"){
            match (visual_count(&f.argument),visual_count(&f.end)) {
                (Ok(min),Ok(max)) if min<=max && (1..=64).contains(&max)=>Some((min,max)),
                _ if inspect=>None,
                (Err(_),_)=>return Err("最少次数应为0至64的整数".into()),
                (_,Err(_))=>return Err("最多次数应为1至64的整数".into()),
                _=>return Err("请检查最少和最多次数".into()),
            }
        }else{None};
        let selected=self.selected;let domain=self.domain;
        let mut changed=self.name!=f.name || self.scope!=f.scope;
        self.scope=f.scope;
        self.name=f.name;
        if !self.name_only{changed|=self.case!=f.match_case;self.case=f.match_case;}
        if domain==Domain::Name{changed|=self.name_case!=f.name_case||self.full_path!=f.full_path;self.name_case=f.name_case;self.full_path=f.full_path;}
        let n=self.active_mut().find_mut(selected).ok_or("条件不存在")?;
        if matches!(n.kind(),"Words"|"Near"|"FuzzyText"|"Contains"|"StartsWith"|"EndsWith"|"Equals"){
            changed|=n.raw!=f.words||n.original["wholeWords"]!=f.whole_words;
            n.raw=f.words;n.original["wholeWords"]=json!(f.whole_words);
        }else if n.kind()=="Pattern"{
            changed|=n.original["fromStart"]!=f.pattern_start||n.original["toEnd"]!=f.pattern_end||n.original["wholeWords"]!=f.whole_words;
            n.original["fromStart"]=json!(f.pattern_start);n.original["toEnd"]=json!(f.pattern_end);n.original["wholeWords"]=json!(f.whole_words);
            if n.original["parts"][n.part]["type"]=="Text"{changed|=n.raw!=f.words;n.raw=f.words;n.original["parts"][n.part]["text"]=json!(n.raw);}
        }else if n.kind()=="VisualPattern"{
            changed|=n.original["visualPattern"]["acrossLines"]!=f.across_lines;
            n.original["visualPattern"]["acrossLines"]=json!(f.across_lines);
            let part=&mut n.original["visualPattern"]["parts"][n.part];
            changed|=n.argument!=f.argument || n.end!=f.end;
            if let Some((min,max))=visual_range {
                part["minimum"]=json!(min);part["maximum"]=json!(max);
                n.argument=min.to_string();n.end=max.to_string();
            } else {
                // Preserve invalid text for per-node diagnostics. Serialization
                // always revalidates the raw fields before producing a DTO.
                n.argument.clone_from(&f.argument);n.end.clone_from(&f.end);
            }
            if part["kind"]=="Literal"{changed|=n.raw!=f.words;n.raw=f.words;part["text"]=json!(n.raw);}
        }else if n.kind()=="FileHash"&&n.original["fileHash"]["source"]=="Values"{
            let old=hash_flags(&n.original);changed|=old!=f.hashes||n.raw!=f.words;n.raw=f.words;
            // Preserve the original ordering for unchanged selections.
            if old!=f.hashes{n.original["fileHash"]["algorithms"]=json!(HASH_ALGORITHMS.iter().enumerate().filter_map(|(i,(a,_))|f.hashes[i].then_some(*a)).collect::<Vec<_>>());}
        }
        if domain==Domain::Body && matches!(n.kind(),"Words"|"WordList"){changed|=n.original["requireAll"]!=f.require_all;n.original["requireAll"]=json!(f.require_all);}
        if domain==Domain::Body && n.kind()=="WordList"{changed|=n.original["wholeWords"]!=f.whole_words;n.original["wholeWords"]=json!(f.whole_words);}
        if n.kind()=="Near"{changed|=n.argument!=f.argument||n.separate!=f.separate;n.argument=f.argument;n.separate=f.separate;}
        else if n.kind()=="LineRange"{changed|=n.argument!=f.argument||n.end!=f.end;n.argument=f.argument;n.end=f.end;}
        else if n.kind()=="FuzzyText"{changed|=n.choice!=f.choice;n.choice=f.choice;}
        if changed { self.check=None; }
        self.dirty|=changed;Ok(())
    }
    fn value(&self)->Result<Value>{
        require(!self.name.trim().is_empty(), "请填写规则集名称。")?;
        require(self.name.encode_utf16().count()<=100, "规则名称不能超过100字符")?;
        self.value_with_name(&self.name, None)
    }
    fn value_with_name(&self, name: &str, trial: Option<&mut Option<InvalidRuleInput>>) -> Result<Value> {
        let mut v=self.original.clone();v["name"]=json!(name);v["matchCase"]=json!(self.case);
        if self.name_only{
            require(self.name_root.is_some(),"请添加名称条件，或启用文件内容条件。")?;
            v["condition"]=condition("Words",vec![]);
            v["nameOnly"]=json!(true);
            v["matchCase"]=json!(false);
        }else{
            v.as_object_mut().unwrap().remove("nameOnly");
            if self.root.kind()=="FileHash"{v["matchCase"]=json!(false);}
        }
        // The physical row map and its children belong to the source editor.
        // Keep the original JSON even for trials. Only the root scope may change here.
        let frozen_rows=self.root.kind()=="LegacyMatchedRows";
        if frozen_rows && !self.name_only {
            require(self.original["condition"]["type"]=="LegacyMatchedRows" && input_check::legacy_rows(&self.root,1),
                "词表物理行条件已变化，请重新读取原文。")?;
        }
        if trial.is_none() && !self.name_only && !frozen_rows { v["condition"]=self.root.serialize(1,&mut 0)?; }
        let name_first=trial.is_some();
        let mut ignored=None;
        let invalid=trial.unwrap_or(&mut ignored);
        if let Some(n)=&self.name_root{
            require(n.name_part_count()<=384,"样式片段较多，请先移除一段再添加。")?;
            v["nameCondition"]=n.serialize_located(1,&mut 0,invalid)?;
            if self.name_case{v["nameMatchCase"]=json!(true);}else{v.as_object_mut().unwrap().remove("nameMatchCase");}
            if self.full_path{v["nameScope"]=json!("FullPath");}else{v.as_object_mut().unwrap().remove("nameScope");}
        } else {
            for key in ["nameCondition","nameMatchCase","nameScope"] { v.as_object_mut().unwrap().remove(key); }
        }
        if name_first && !self.name_only && !frozen_rows { v["condition"]=self.root.serialize_located(1,&mut 0,invalid)?; }
        if !self.name_only {v["condition"]=with_scope(&v["condition"],&self.scope)?;}
        detach_changed_sources(&self.original,&mut v);
        Ok(v)
    }
}
struct SourceEdit{request:Value,document:Value,codec:Codec,preamble:usize,original:Value,line_endings:i32}
struct PendingTextExport {
    id: String,
    kind: &'static str,
    token: String,
    source: rule_source::TextExport,
}
#[derive(Default)]
pub(super) struct Book { confirmed_save:u64, list_filter:super::rule_organization::ListFilter, token:Option<String>,rules:Vec<Value>,draft:Option<Draft>,conflict:bool,import_pending:bool,source_edit:Option<SourceEdit>,text_export:Option<(i32, Vec<PendingTextExport>)>, selection_export: Option<(i32, PendingTextExport)> }
fn source_key(kind:&str)->&'static str{if kind=="Name"{"nameTextSource"}else{"bodyTextSource"}}
fn exportable(rule: &Value, kind: &str) -> bool {
    if kind == "Name" { return !rule["nameCondition"].is_null(); }
    !rule["bodyTextSource"].is_null() || (rule["nameOnly"] != true
        && rule["bodyFileListSnapshot"].is_null() && rule["condition"]["type"] != "FileHash")
}
fn source_editable(rule:&Value,kind:&str)->bool{
    let s=&rule[source_key(kind)];
    s.is_object() && (kind=="Name" || rule["bodyFileListSnapshot"].is_null())
}
pub(super) fn wordlist_body_scope(original:&Value,incoming:&Value)->Result<(Value,Option<String>)>{
    let mut scoped=incoming.as_object().cloned().ok_or("词表预检条件无效")?;
    let supports_metadata=!matches!(incoming["type"].as_str(),Some("Near"|"LineRange"|"VisualPattern"));
    let mut removed=Vec::new();
    for (key,label) in [("includeFileName","文件名"),("includeFolderPath","所在位置")] {
        if original[key]==true && !supports_metadata {removed.push(label);}
        if supports_metadata && original[key]==true {scoped.insert(key.into(),json!(true));}
        else {scoped.remove(key);}
    }
    for key in ["bodyLines","bodyLineByLine"] {
        if let Some(value)=original.get(key) {scoped.insert(key.into(),value.clone());}
        else {scoped.remove(key);}
    }
    let notice=(!removed.is_empty()).then(||format!("此条件只检查正文，原来的{}不再参与正文查找。",removed.join("和")));
    Ok((Value::Object(scoped),notice))
}
fn preview_entries(result:&Value,kind:&str)->Result<usize>{
    require(result["kind"]==kind,"词表预检用途不一致")?;
    let issues=result["issues"].as_array().ok_or("词表预检缺少问题列表")?;
    if let Some(issue)=issues.first(){return Err(format!("第 {} 行：{}",issue["line"],issue["reason"].as_str().unwrap_or("请检查词表")).into());}
    let entries=result["entries"].as_u64().filter(|n|*n>0&&*n<=4096).ok_or("词表预检条数无效")? as usize;
    require(if kind=="Name"{result["nameCondition"].is_object()&&result["bodyCondition"].is_null()}else{result["bodyCondition"].is_object()&&result["nameCondition"].is_null()},"词表预检条件无效")?;
    Ok(entries)
}
fn replace_source(rule:&Value,preview:&Value,kind:&str)->Result<Value>{
    preview_entries(preview,kind)?;
    require(source_editable(rule,kind),"无法确认当前条件的词表原文。")?;
    let mut updated=rule.clone();
    updated[source_key(kind)]=preview["source"].clone();
    if kind=="Name" {
        updated["nameCondition"]=preview["nameCondition"].clone();
    }else{
        let (body,notice)=wordlist_body_scope(&rule["condition"],&preview["bodyCondition"])?;
        if let Some(notice)=notice {return Err(format!("{notice}请先在规则中调整查找范围，再编辑词表。").into());}
        updated["condition"]=body;
    }
    Ok(updated)
}
impl Book{
    pub(super) fn disabled_ids(&self)->Option<Vec<String>>{self.list_filter.disabled_ids()}
    pub(super) fn catalog(&self) -> (Option<&str>, &[Value]) {
        (self.token.as_deref(), &self.rules)
    }
    // Opening the catalog does not select or parse the first saved rule.
    fn open_catalog(&mut self, value: Value) -> Result<()> {
        let (token, rules) = snapshot(value)?;
        self.token = Some(token);
        self.rules = rules;
        Ok(())
    }
    fn load(&mut self,value:Value)->Result<()>{
        self.load_target(value, None)
    }
    fn load_package(&mut self, value:Value, change:super::rule_packages::Change) -> Result<()> {
        self.clean()?;
        let target=match change {
            super::rule_packages::Change::Imported(id)=>Some(id),
            super::rule_packages::Change::PreserveSelection=>self.draft.as_ref()
                .and_then(|draft|draft.original["id"].as_str())
                .filter(|id|value["rules"].as_array().is_some_and(|rows|rows.iter().any(|row|row["id"]==*id)))
                .map(str::to_owned),
        };
        self.load_target(value,target.as_deref())
    }
    pub(super) fn refresh_package(&mut self, value:Value, change:super::rule_packages::Change,
        data:&Path, weak:&slint::Weak<SearchWindow>) -> Result<()> {
        self.load_package(value,change)?;
        self.list_filter.refresh(data);
        super::file_list_journal::publish(data,weak);
        self.render(weak);
        post(weak,|ui|ui.invoke_reveal_selected_rule());
        Ok(())
    }
    fn load_target(&mut self, value: Value, target: Option<&str>) -> Result<()> {
        let (token,rules)=snapshot(value)?;
        let rule = match target {
            Some(id) => Some(rules.iter().find(|rule| rule["id"] == id).ok_or("该规则已不存在，请重新选择。")?),
            None => rules.first(),
        };
        self.draft=rule.cloned().map(|r|Draft::open(r,false)).transpose()?;
        self.token=Some(token);self.rules=rules;self.conflict=false;self.import_pending=false;self.source_edit=None;self.text_export=None;self.selection_export=None;Ok(())
    }
    fn draft(&mut self)->Result<&mut Draft>{self.draft.as_mut().ok_or("请先选择规则".into())}
    fn clean(&self)->Result<()>{require(!self.draft.as_ref().is_some_and(|d|d.dirty),"请先保存或放弃当前修改")}
    pub(super) fn selected_saved(&self, id: &str) -> Result<&Value> {
        require(self.draft.as_ref().is_some_and(|draft| draft.original["id"] == id), "当前规则已变化")?;
        self.rules.iter().find(|rule| rule["id"] == id).ok_or("请先选择已保存的规则集。".into())
    }

    fn conflict_candidate(&self,id:&str,form:&Form)->Result<Value>{
        let mut draft=self.draft.clone().ok_or("请先选择规则集。")?;
        require(self.conflict && self.source_edit.is_none() && draft.original["id"]==id &&
            draft.selected.to_string()==form.key,"当前编辑已变化，请重新检查。")?;
        let mut value=if draft.editable{
            draft.apply(form.clone())?;
            draft.value()?
        }else{draft.original};
        let name=form.name.trim();
        require(!name.is_empty() && name.encode_utf16().count()<=100,"请先填写有效的规则集名称。")?;
        value["name"]=json!(name);
        Ok(value)
    }

    fn resolve_conflict(&mut self,id:&str,copy:bool,form:Form,peer:&mut Peer,data:&Path,weak:&slint::Weak<SearchWindow>)->Result<bool>{
        use slint::ComponentHandle;
        let mut candidate=self.conflict_candidate(id,&form)?;
        let latest=peer.call("ruleSnapshot",json!({}))?;
        let (token,rules)=snapshot(latest)?;
        let existing=rules.iter().find(|rule|rule["id"]==id);
        let next=if copy{
            let original=self.draft.as_ref().unwrap();
            let previous=original.copied_organization.clone().or_else(||self.list_filter.organization(id))
                .ok_or("规则整理信息无法读取，请先解决后再复制。")?;
            let organization=match &form.organization{
                Some(input)=>input.validate(id,Some(&previous))?,None=>previous,
            };
            if !confirm_text_loss(weak,&original.original,&candidate,form.clone(),true){return Ok(false);}
            candidate["name"]=json!(text_import::unique_name(field(&candidate,"name")?,&rules));
            candidate["id"]=json!(crate::new_guid()?);
            require(!rules.iter().any(|r|r["id"]==candidate["id"]),"规则标识重复")?;
            let mut draft=Draft::open(candidate,true)?;
            draft.copied_organization=Some(organization);
            Some(draft)
        }else{
            let question=if existing.is_some(){"重新载入已保存的规则？当前未保存的编辑会被放弃，请先复制需要保留的内容。"}
                else{"当前规则已移除。放弃未保存的编辑并打开其他规则？请先复制需要保留的内容。"};
            let (send,answer)=std::sync::mpsc::sync_channel(1);
            let identity=id.to_owned();
            post(weak,move|ui|{
                let valid=||ui.get_section()==2 && !ui.get_exit_pending() && ui.get_rule_conflict() &&
                    ui.get_rule_id()==identity.as_str() && crate::rule_form(&ui)==form;
                let yes=valid() && crate::desktop_shell::confirm_with_default_no(ui.window(),"重新载入规则",question).unwrap_or(false) && valid();
                let _=send.send(yes);
            });
            if !answer.recv().unwrap_or(false){return Ok(false);}
            existing.or_else(||rules.first()).cloned().map(|r|Draft::open(r,false)).transpose()?
        };
        let (again,observed)=snapshot(peer.call("ruleSnapshot",json!({}))?)?;
        require(again==token && same_rules(&rules,&observed),"规则再次变化，当前编辑已保留，请重新检查。")?;
        self.draft=next;self.token=Some(token);self.rules=rules;
        self.conflict=false;self.import_pending=false;self.text_export=None;self.selection_export=None;
        self.list_filter.refresh(data);
        Ok(true)
    }

    fn copy_saved(&mut self, id: &str, data: &Path, peer: &mut Peer) -> Result<()> {
        let mut copy = self.selected_saved(id)?.clone();
        let (token, rules) = snapshot(peer.call("ruleSnapshot", json!({}))?)?;
        require(self.token.as_deref() == Some(&token) && same_rules(&rules, &self.rules),
            "规则已变化，请重新读取后再复制。")?;
        let stamp = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
        let new_id = format!("{:08x}{:024x}", std::process::id(), stamp);
        require(!self.rules.iter().any(|rule| rule["id"] == new_id), "规则标识重复")?;
        let name = field(&copy, "name")?;
        let name_taken = |candidate: &str| rules.iter().any(|rule|
            rule["name"].as_str().is_some_and(|name| name.to_uppercase() == candidate.to_uppercase()));
        let copied_name = (2..=1002).find_map(|number| {
            let suffix = format!("（{number}）");
            let mut length = 100 - suffix.encode_utf16().count();
            let prefix = name.chars().take_while(|ch| {
                if ch.len_utf16() > length { return false; }
                length -= ch.len_utf16();
                true
            }).collect::<String>();
            let candidate = format!("{}{suffix}", prefix.trim_end());
            (!name_taken(&candidate)).then_some(candidate)
        }).ok_or("无法为规则副本分配名称")?;
        copy["id"] = json!(new_id);
        copy["name"] = json!(copied_name);
        let mut draft = Draft::open(copy, true)?;
        draft.copied_organization = Some(super::rule_organization::load(data)?.remove(id).unwrap_or_default());
        self.draft = Some(draft);
        self.conflict = false;
        self.import_pending = false;
        self.source_edit = None;
        self.text_export = None;
        Ok(())
    }

    pub(super) fn save_file_list(&mut self, peer:&mut Peer, data:&Path, baseline:&str, id:&str,
        mut rule:Value, retain:bool, weak:&slint::Weak<SearchWindow>)->Result<()> {
        require(self.token.as_deref()==Some(baseline) && !self.conflict, "规则已变化，请重新读取。")?;
        let mut rules=self.rules.clone();
        let selected=if id.is_empty() {
            require(rules.len()<1000, "规则数量超过限制")?;
            let name=field(&rule,"name")?.trim();
            require(!name.is_empty() && !name.chars().any(char::is_control),"请填写有效的新规则名称。")?;
            let mut name=name.to_owned();
            while name.encode_utf16().count()>100 { name.pop(); }
            let mut candidate=name.trim_end().to_owned();
            for number in 2..=1001 {
                use windows::Win32::Globalization::{CompareStringOrdinal,CSTR_EQUAL};
                let next=candidate.encode_utf16().collect::<Vec<_>>();
                if !rules.iter().any(|r| {
                    let old=r["name"].as_str().unwrap_or_default().encode_utf16().collect::<Vec<_>>();
                    (unsafe{ CompareStringOrdinal(&old,&next,true) })==CSTR_EQUAL
                }) { break; }
                let suffix=format!("（{number}）");
                while name.encode_utf16().count()+suffix.encode_utf16().count()>100 {name.pop();}
                candidate=format!("{}{suffix}",name.trim_end());
            }
            rule["name"]=candidate.into();
            rule["id"]=super::new_guid()?.into();
            rules.push(rule);
            rules.len()-1
        } else {
            require(!retain,"请先保存或放弃当前编辑，再重组保存来源。")?;
            let replacement=super::file_list_session::replace_body(self.selected_saved(id)?,&rule)?;
            let index=rules.iter().position(|r|r["id"]==id).ok_or("原规则已变化。")?;
            rules[index]=replacement;
            index
        };
        let draft=if retain { None } else { Some(Draft::open(rules[selected].clone(),false)?) };
        let pending=super::file_list_journal::Pending::begin(data,peer,&rules[selected])?;
        if let Err(error)=self.write_verified_rules(&rules,true,true,peer) {
            if !error.is::<UnconfirmedRuleWrite>() {pending.resolve(data)?;}
            return Err(error);
        }
        pending.verify(data,peer,&self.rules)?;
        if let Some(draft)=draft { self.draft=Some(draft); self.render(weak); }
        else { self.render_list(weak); }
        Ok(())
    }

    pub(super) fn observe_file_list(&mut self, data:&Path, peer:&mut Peer, retain:bool,
        expected:&super::file_list_journal::Pending, weak:&slint::Weak<SearchWindow>)->Result<()> {
        let pending=super::file_list_journal::load(data)?.ok_or("没有待核对的词表组合保存。")?;
        require(&pending==expected,"待核对登记已变化，请重新打开窗口核对。")?;
        let value=peer.call("ruleSnapshot",json!({}))?;
        let (token,rules)=snapshot(value.clone())?;
        pending.verify(data,peer,&rules)?;
        if retain {
            self.token=Some(token);
            self.rules=rules;
            self.render_list(weak);
        } else {
            self.load_target(value,Some(&pending.id))?;
            self.render(weak);
        }
        Ok(())
    }

    fn write_verified_rules(&mut self, rules: &[Value], text: bool, legacy: bool, peer: &mut Peer) -> Result<()> {
        let command = json!({"expectedToken":self.token,"rules":rules,
            "supportsTextSources":text,"supportsLegacyRowCounting":legacy,
            "supportsLegacyPerLine":legacy,"supportsFileListSources":legacy});
        require(serde_json::to_vec(&command)?.len() < 768 * 1024, "规则内容过多")?;
        let written = (|| -> Result<_> {
            let response = peer.call("saveRules", command)
                .map_err(|e| UnconfirmedRuleWrite(format!("规则写入状态无法确认：{e}。请先重新读取。")))?;
            require(response["saved"] != false, "规则已被其他操作修改，本次未写入。")?;
            (|| -> Result<_> {
                let (token, returned) = snapshot(response.clone())?;
                require(response["saved"] == true && same_rules(rules, &returned), "规则写入回执无法确认，请重新读取。")?;
                let (actual_token, actual) = snapshot(peer.call("ruleSnapshot", json!({}))?)?;
                require(actual_token == token && same_rules(&returned, &actual), "写入后的读取结果已变化，请重新读取。")?;
                Ok((token, actual))
            })().map_err(|error| UnconfirmedRuleWrite(error.to_string()).into())
        })();
        let (token, actual) = written.inspect_err(|_| self.conflict = true)?;
        self.token = Some(token);
        self.rules = actual;
        Ok(())
    }
    pub(super) fn open_temporary(&mut self, condition:Value, match_case:bool, peer:&mut Peer, weak:&slint::Weak<SearchWindow>)->Result<()> {
        self.clean()?;
        if self.token.is_none() { self.load(peer.call("ruleSnapshot",json!({}))?)?; }
        let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
        let id=format!("{:08x}{:024x}",std::process::id(),stamp);
        require(!self.rules.iter().any(|rule|rule["id"]==id),"规则标识重复")?;
        let source=temporary_sources::Source::in_content(&condition)?;
        let scoped=super::scan_conditions::BodyScope::read(&condition)?.active();
        let condition=rule_condition_from_temporary(condition)?;
        let value=json!({"id":id,"name":"新规则集","condition":condition,"matchCase":match_case});
        let mut draft=Draft::open(value,true)?;
        if source.is_some() || scoped { draft.editable=true; }
        require(draft.editable,"当前临时条件无法填入规则编辑器。")?;
        self.draft=Some(draft);
        self.render(weak);
        post(weak,|ui|{ui.set_rule_pane(1);ui.set_focus_rule_name(true);ui.set_section(2);});
        Ok(())
    }
    fn new_template(&mut self,discard:bool)->Result<()> {
        if !discard { self.clean()?; }
        require(self.token.is_some(),"请先加载规则")?;
        let id=super::new_guid()?;
        require(!self.rules.iter().any(|r|r["id"]==id),"规则标识重复")?;
        let template=Draft::open(json!({"id":id,"name":"新规则集",
            "condition":condition("Words",vec![]),"matchCase":false}),false)?;
        self.draft=Some(template);
        self.source_edit=None;
        self.text_export=None;
        self.selection_export=None;
        self.import_pending=false;
        self.conflict=false;
        Ok(())
    }

    fn change_fragment(&mut self,key:Option<u64>,index:Option<usize>,op:String,f:Form)->Result<()>{
        let mut candidate=self.draft()?.clone();
        candidate.apply(f)?;
        if let Some(key)=key{
            require(candidate.active().find(key).is_some(),"完整条件中的节点已变化。")?;
            candidate.select(key);
        }
        let d=&mut candidate;
        if d.domain==Domain::Name && matches!(op.as_str(),"Text"|"AnyText"|"OneCharacter"){
            require(d.active().name_part_count()<384,"样式片段较多，请先移除一段再添加。")?;
        }
        let selected=d.selected;let n=d.active_mut().find_mut(selected).ok_or("条件不存在")?;
        let visual=n.kind()=="VisualPattern";
        require(visual||n.kind()=="Pattern","请选择组合条件")?;
        let parts=if visual{&mut n.original["visualPattern"]["parts"]}else{&mut n.original["parts"]};
        let parts=parts.as_array_mut().ok_or("片段结构无效")?;
        if let Some(index)=index{
            require(index<parts.len(),"片段选择已变化")?;
            n.part=index;
        }
        let insert=if visual{VISUAL_KINDS.iter().any(|(k,_)|*k==op)}else{matches!(op.as_str(),"Text"|"AnyText"|"OneCharacter")};
        let changed=insert||matches!(op.as_str(),"remove"|"up"|"down");
        match op.as_str(){
            _ if insert=>{
                require(parts.len()<if visual{12}else{64},"片段数超过限制")?;
                n.part+=1;parts.insert(n.part,if visual{visual_part(&op,"")}else{json!({"type":op,"text":""})});
            }
            "remove"=>{
                require(!visual || parts.len()>1,"至少保留一个片段")?;
                parts.remove(n.part);
                if parts.is_empty(){parts.push(json!({"type":"Text","text":""}));}
                n.part=n.part.min(parts.len()-1);
            }
            "up"|"down"=>{
                let next=if op=="up"{n.part.checked_sub(1)}else{n.part.checked_add(1)}.filter(|&i|i<parts.len()).ok_or("已到片段边界")?;
                parts.swap(n.part,next);n.part=next;
            }
            _=>{
                let i=op.parse::<usize>()?;require(i<parts.len(),"片段不存在")?;n.part=i;
            }
        }
        n.raw=parts[n.part]["text"].as_str().unwrap_or("").to_owned();
        if visual{n.argument=parts[n.part]["minimum"].as_u64().ok_or("片段最少次数无效")?.to_string();n.end=parts[n.part]["maximum"].as_u64().ok_or("片段最多次数无效")?.to_string();}
        d.dirty|=changed;
        self.draft=Some(candidate);
        Ok(())
    }

    fn local(&mut self,action:Action)->Result<()>{
        if action.edits_current_draft() && !matches!(&action,Action::Node(..)|Action::CheckInputs(..)|Action::FullRelation(..)|Action::SetWordSource(..)) {
            if let Some(d)=self.draft.as_mut() { d.check=None; }
        }
        match action{
            Action::CheckInputs(f)=>{
                require(self.source_edit.is_none(),"来源正在读取或结束读取，请完成后再检查输入。")?;
                let d=self.draft()?;
                if d.editable { d.apply_for_inspection(f)?; }
                let check=input_check::Check::run(d.active());
                if let Some(key)=check.first { d.select(key); }
                d.check=Some(check);
            }
            Action::New(text,case)=>{
                self.clean()?;require(self.token.is_some(),"请先加载规则")?;
                let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
                let id=format!("{:08x}{:024x}",std::process::id(),stamp);
                require(!self.rules.iter().any(|r|r["id"]==id),"规则标识重复")?;
                self.draft=Some(Draft::open(json!({"id":id,"name":"新规则集","condition":condition("Words",text.lines().map(str::to_owned).collect()),"matchCase":case}),true)?);
            }
            Action::NewName=>{
                self.clean()?;require(self.token.is_some(),"请先加载规则")?;
                let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
                let id=format!("{:08x}{:024x}",std::process::id(),stamp);
                require(!self.rules.iter().any(|r|r["id"]==id),"规则标识重复")?;
                self.draft=Some(Draft::open(json!({"id":id,"name":"新名称规则","condition":condition("Words",vec![]),"matchCase":false,"nameOnly":true,"nameCondition":name_condition("Contains","")}),true)?);
            }
            Action::SetWordSource(id,key,name_list,condition,f)=>{
                require(!self.conflict && !self.import_pending && self.source_edit.is_none(),"当前不能更改词表来源。")?;
                let mut candidate=self.draft()?.clone();
                let selected=candidate.selected;
                require(candidate.editable && (name_list || !candidate.name_only) && candidate.original["id"]==id &&
                    (candidate.domain==Domain::Name)==name_list && selected.to_string()==key &&
                    candidate.active().find(selected).is_some_and(|n|n.children.is_empty() &&
                        (n.kind()=="WordList" || if name_list { structure::literal(n.kind()) } else { n.kind()=="Words" })),
                    "词表条件已变化，未替换来源。")?;
                require(condition["type"]=="WordList" && editable_condition(&rule_condition_from_temporary(condition.clone())?),
                    "请选择有效的本机词表。")?;
                let source=temporary_sources::Source::read(&condition)?;
                candidate.apply(f)?;
                let domain=candidate.domain;
                let node=candidate.active_mut().find_mut(selected).ok_or("条件不存在")?;
                let value=if name_list {
                    let mut value=name_condition("WordList","");
                    value["wordList"]=condition["wordList"].clone();
                    require(editable_name(&value),"名称词表来源无法确认。")?;
                    value
                } else {
                    rule_condition_from_temporary(source.condition(node.original["requireAll"]==true,node.original["wholeWords"]==true))?
                };
                if node.original!=value {
                    let mut replacement=make_node(selected,"WordList",domain);
                    replacement.original=value;
                    let old=std::mem::replace(node,replacement);
                    candidate.remember_type(old);
                    candidate.check=None;
                }
                self.draft=Some(candidate);
            }
            Action::SetHashSource(id,condition,f)=>{
                require(!self.conflict && !self.import_pending && self.source_edit.is_none(),"当前不能更改文件校验来源。")?;
                let mut candidate=self.draft()?.clone();
                require(candidate.original["id"]==id && candidate.domain==Domain::Body &&
                    candidate.root.key==candidate.selected && candidate.root.kind()=="FileHash","文件校验规则已变化。")?;
                let source=temporary_sources::Source::read(&condition)?;
                require(source.is_hash(),"请选择文件校验来源。")?;
                let value=rule_condition_from_temporary(source.condition(false,false))?;
                require(editable_condition(&value),"文件校验来源无法确认。")?;
                candidate.apply(f)?;
                let node=&mut candidate.root;
                node.raw=value["fileHash"]["values"].as_array().unwrap().iter().filter_map(Value::as_str).collect::<Vec<_>>().join("\n");
                if node.original["fileHash"]!=value["fileHash"]{
                    candidate.dirty=true;
                    candidate.check=None;
                }
                node.original["fileHash"]=value["fileHash"].clone();
                self.draft=Some(candidate);
            }
            Action::NewHash=>{
                self.clean()?;require(self.token.is_some(),"请先加载规则")?;
                let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
                let id=format!("{:08x}{:024x}",std::process::id(),stamp);
                require(!self.rules.iter().any(|r|r["id"]==id),"规则标识重复")?;
                self.draft=Some(Draft::open(json!({"id":id,"name":"新文件校验规则","condition":make_node(1,"FileHash",Domain::Body).original,"matchCase":false}),true)?);
            }
            Action::EnableBody(enabled,f)=>{
                let d=self.draft()?;
                d.apply(f)?;
                if enabled==d.name_only{
                    d.name_only=!enabled;
                    d.check=None;
                    d.dirty=true;
                    if !enabled && d.name_root.is_some(){d.domain(Domain::Name)?;}
                }
            }
            Action::Domain(name,f)=>{
                let d=self.draft()?;
                if d.editable{d.apply(f)?;}
                d.domain(if name{Domain::Name}else{Domain::Body})?;
            }
            Action::AddName(f)=>{
                let d=self.draft()?;d.apply(f)?;
                require(d.name_root.is_none(),"已有名称条件")?;
                if let Some(name)=d.disabled_name.take() { d.name_root=Some(name); }
                else {
                    let key=d.next;d.next+=1;
                    d.name_root=Some(make_node(key,"Contains",Domain::Name));d.name_selected=Some(key);
                }
                d.domain(Domain::Name)?;d.check=None;d.dirty=true;
            }
            Action::DisableName(f)=>{
                let d=self.draft()?;d.apply(f)?;
                require(d.name_root.is_some(),"名称条件已停用。")?;
                d.disabled_name=d.name_root.take();
                d.domain=Domain::Body;d.selected=d.body_selected;
                d.check=None;d.dirty=true;
            }
            Action::Select(id)=>{self.clean()?;let r=self.rules.iter().find(|r|r["id"]==id).ok_or("规则不存在")?;self.draft=Some(Draft::open(r.clone(),false)?);}
            Action::Node(key,f)=>{
                let d=self.draft()?;
                if d.editable{d.apply(f)?;}
                let key=key.parse::<u64>()?;
                require(d.active().kind()!="LegacyMatchedRows" || key==d.active().key,"请通过词表原文编辑器修改物理行条件。")?;
                require(d.active().find(key).is_some(),"条件不存在")?;d.select(key);
            }
            Action::Wrap(kind,f)=>{
                let d=self.draft()?;d.apply(f)?;
                let domain=d.domain;let (max_nodes,_)=domain.limits();let max_depth=domain.edit_levels();let selected=d.selected;
                require(matches!(kind.as_str(),"All"|"Any"|"Not")||domain==Domain::Body&&kind=="LineRange","无效逻辑组")?;
                require(d.active().kind()!="FileHash","文件校验必须独立，不能嵌入逻辑组")?;
                require(d.active().kind()!="LegacyMatchedRows","请通过词表原文编辑器修改物理行条件。")?;
                require(d.active().node_count()<max_nodes,"条件数超过限制")?;
                require(d.active().level(selected).unwrap_or(max_depth+1)+d.active().find(selected).map(Node::depth).unwrap_or(max_depth+1)<=max_depth,"条件嵌套超过限制")?;
                let key=d.next;d.next+=1;let n=d.active_mut().find_mut(selected).ok_or("条件不存在")?;
                let old=std::mem::replace(n,make_node(key,&kind,domain));
                n.children.push(old);d.select(key);d.remember_wrap(key,selected);
            }
            Action::Add(f)=>{let d=self.draft()?;d.apply(f)?;d.structural(2)?;}
            Action::Remove(f)=>{let d=self.draft()?;d.apply(f)?;d.structural(4)?;}
            Action::Structure(op,f)=>{let d=self.draft()?;d.apply(f)?;d.structural(op as usize)?;}
            Action::FullRelation(key,previous,target,f)=>{
                let key=key.parse::<u64>()?;
                let draft=self.draft()?;
                require(draft.editable && draft.selected.to_string()==f.key &&
                    draft.active().find(key).is_some_and(|node|node.kind()==previous),
                    "完整条件中的节点已变化。")?;
                let mut candidate=draft.clone();
                candidate.apply(f)?;
                candidate.select(key);
                candidate.change_relation(&target)?;
                candidate.check=None;
                *draft=candidate;
            }
            Action::ChangeKind(kind,f)=>{
                let d=self.draft()?;d.apply(f)?;
                let selected=d.selected;let domain=d.domain;
                if matches!(kind.as_str(),"RequireAny"|"RequireAll"|"All"|"Any"|"Not") ||
                    domain == Domain::Name && structure::literal(&kind) &&
                    d.active().find(selected).is_some_and(|n| structure::literal(n.kind())) {
                    return d.change_relation(&kind);
                }
                let n=d.active_mut().find_mut(selected).ok_or("条件不存在")?;
                if n.kind()=="WordList" && n.children.is_empty() &&
                    (domain==Domain::Name && kind=="Contains" || domain==Domain::Body && kind=="Words") {
                    let mut replacement=make_node(selected,&kind,domain);
                    if domain==Domain::Body {
                        replacement.original["requireAll"]=n.original["requireAll"].clone();
                        replacement.original["wholeWords"]=n.original["wholeWords"].clone();
                    }
                    let old=std::mem::replace(n,replacement);
                    d.remember_type(old);
                    d.check=None;
                    return Ok(());
                }
                let valid=if domain==Domain::Name{matches!(kind.as_str(),"Contains"|"StartsWith"|"EndsWith"|"Equals"|"NoExtension"|"Pattern")&&matches!(n.kind(),"Contains"|"StartsWith"|"EndsWith"|"Equals"|"NoExtension"|"Pattern")}
                    else{(matches!(kind.as_str(),"Words"|"Near"|"FuzzyText")&&matches!(n.kind(),"Words"|"Near"|"FuzzyText"))||
                        kind=="VisualPattern"&&n.kind()=="Words"||kind=="Words"&&n.kind()=="VisualPattern"};
                require(valid&&n.children.is_empty(),"仅能转换普通叶条件")?;
                if n.kind()==kind{return Ok(());}
                if n.kind()=="Pattern"{
                    require(n.original["parts"].as_array().is_some_and(|p|p.len()==1&&p[0]["type"]=="Text")&&n.original["fromStart"]==false&&n.original["toEnd"]==false,"请先将组合简化为单个文字片段并取消首尾限定")?;
                }
                if kind=="VisualPattern"{
                    require(!n.raw.contains(['\r','\n','\0'])&&n.raw.encode_utf16().count()<=256&&n.original["wholeWords"]!=true,"请先保留一段单行文字并取消完整词语，再改为正文样式")?;
                }
                if n.kind()=="VisualPattern"{
                    require(n.original["visualPattern"]["parts"].as_array().is_some_and(|p|p.len()==1&&p[0]["kind"]=="Literal"&&p[0]["minimum"]==1&&p[0]["maximum"]==1)&&n.original["visualPattern"]["acrossLines"]==false,"请先简化为单个固定文字片段并取消跨行")?;
                }
                require(kind!="NoExtension"||n.raw.is_empty(),"请先清空名称文字，再改为无扩展名")?;
                // Conversion is explicit; keep text and whole-word option
                // instead of silently truncating words.
                let mut replacement=make_node(n.key,&kind,domain);replacement.raw=n.raw.clone();
                if kind!="NoExtension"{replacement.original["wholeWords"]=n.original["wholeWords"].clone();}
                if kind=="Pattern"{
                    replacement.original["parts"]=json!([{"type":"Text","text":n.raw}]);
                    replacement.original["fromStart"]=json!(matches!(n.kind(),"StartsWith"|"Equals"));
                    replacement.original["toEnd"]=json!(matches!(n.kind(),"EndsWith"|"Equals"));
                }
                if kind=="VisualPattern"{replacement.original["visualPattern"]["parts"]=json!([visual_part("Literal",&n.raw)]);}
                let old=std::mem::replace(n,replacement);d.remember_type(old);
            }
            Action::PatternPart(op,f)=>self.change_fragment(None,None,op,f)?,
            Action::FullPart(key,index,op,f)=>self.change_fragment(Some(key.parse()?),Some(index),op,f)?,
            _=>return Err("Not a local rule operation".into()),
        }
        Ok(())
    }
    pub(super) fn saved(&self)->Result<Value>{
        self.clean()?;let d=self.draft.as_ref().ok_or("请先选择规则")?;
        let rule=self.rules.iter().find(|r|r["id"]==d.original["id"]).cloned().ok_or("请先保存规则")?;
        for_execution(rule)
    }
    pub(super) fn saved_current(&self,latest:Value)->Result<Value>{
        let (token,rules)=snapshot(latest)?;
        require(self.token.as_deref()==Some(token.as_str())&&same_rules(&rules,&self.rules)&&!self.conflict,"规则已变化，请重新加载后再查找")?;
        self.saved()
    }
    pub(super) fn trial_current(&mut self, form: Form, latest: Value) -> Result<Value> {
        let mut draft = self.draft.clone().ok_or("先新建或选择一个规则集。")?;
        require(!self.conflict, "规则已变化，请先处理当前编辑。")?;
        require(form.key == draft.selected.to_string(), "条件选择已变化")?;
        let (_, current) = snapshot(latest)?;
        let selected = |rule: &&Value| rule["id"] == draft.original["id"];
        require(self.rules.iter().find(selected) == current.iter().find(selected), "规则已变化，请重新加载后再试查")?;
        if !draft.editable {
            return for_execution(draft.original);
        }
        let first = form.argument.parse::<u64>();
        let last = form.end.parse::<u64>();
        if let Err(error) = draft.apply_for_inspection(form) {
            let focus = if first.is_err() || first.is_ok_and(|n| n > 64) {
                RuleValidationFocus::Argument
            } else if last.is_err() || last.is_ok_and(|n| !(1..=64).contains(&n)) {
                RuleValidationFocus::End
            } else { RuleValidationFocus::Argument };
            return Err(TrialInputError { message:error.to_string(), focus, reveal_node:false }.into());
        }
        let mut invalid=None;
        match draft.value_with_name(draft.name.trim(), Some(&mut invalid)) {
            Ok(value) => for_execution(value),
            Err(error) => {
                let Some(invalid)=invalid else {return Err(error)};
                let reveal_node = (draft.domain, draft.selected) != (invalid.domain, invalid.node);
                if reveal_node {
                    draft.domain(invalid.domain)?;
                    draft.select(invalid.node);
                    self.draft=Some(draft);
                }
                Err(TrialInputError { message:error.to_string(), focus:invalid.focus, reveal_node }.into())
            }
        }
    }
    pub(super) fn show_trial_input_error(&mut self, error: &(dyn std::error::Error + 'static), weak: &slint::Weak<SearchWindow>) {
        let Some(error)=error.downcast_ref::<TrialInputError>() else {return};
        if error.reveal_node { self.render(weak); }
        let focus=error.focus;
        post(weak,move|ui| {
            if ui.get_section()==2 && !ui.get_exit_pending() {
                ui.set_rule_pane(1);
                ui.set_trial_validation_focus(focus);
            }
        });
    }
    fn prepare_import(&mut self,import:&ImportText,root:&Path,policy:&Policy,peer:&mut Peer)->Result<(usize,String)>{
        let ImportText{name,input,is_name,all,from_file,encoding,wildcards,normalize_quotes}=import;
        let (name,text,is_name,all,from_file,encoding)=(name.as_str(),input.as_str(),*is_name,*all,*from_file,encoding.as_str());
        self.clean()?;require(self.token.is_some()&&!self.conflict,"请重新读取规则后再导入")?;
        require(!name.trim().is_empty()&&name.encode_utf16().count()<=100,"请输入有效规则名称")?;
        require(!self.rules.iter().any(|r|r["name"].as_str().is_some_and(|s|s.eq_ignore_ascii_case(name))),"请为导入规则使用不同名称")?;
        require(!text.trim().is_empty()&&text.encode_utf16().count()<=128*1024&&!text.contains('\0'),"词表输入为空或过长")?;
        let kind=if is_name{"Name"}else{"Content"};
        let (file,input,expected_encoding)=if from_file{
            require(matches!(encoding,"Automatic"|"Utf8"|"Utf16LittleEndian"|"Utf16BigEndian"|"Utf32LittleEndian"|"Utf32BigEndian"|"Chinese"),"无效的词表编码")?;
            let path=rule_source::import_path(root,text,policy)?;
            (json!({"path":path.to_str().ok_or("词表路径无效")?,"encoding":encoding,"matchWholeName":true,"previewSha256":null}),Value::Null,encoding)
        }else{(Value::Null,json!(text),"Utf8")};
        let request=json!({"kind":kind,"file":file,"text":input,"wildcards":wildcards,"requireAll":all,"normalizeQuotes":normalize_quotes});
        require(serde_json::to_vec(&request)?.len()<768*1024,"词表输入超过通信限制")?;
        let result=peer.call("previewRuleTextImport",request)?;
        let entries=preview_entries(&result,kind)?;
        let source=&result["source"];let sha=field(source,"sha256")?;
        require(sha.len()==64&&sha.bytes().all(|c|c.is_ascii_hexdigit())&&source["encoding"]==expected_encoding&&
            source["base64"].as_str().is_some_and(|s|!s.is_empty()&&s.len()<768*1024)&&
            source["wildcards"]==*wildcards&&source["requireAll"]==all&&source["normalizeQuotes"]==*normalize_quotes&&
            (source["referenceCase"]==true)==!is_name&&source["countMatchedRows"]!=true&&source["regexOperands"]!=true,"词表原文回执无效")?;
        rule_source::source_bytes(source)?;
        let stamp=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)?.as_nanos();
        let id=format!("{:08x}{:024x}",std::process::id(),stamp);
        require(!self.rules.iter().any(|r|r["id"]==id),"规则标识重复")?;
        let rule=if is_name{
            require(result["nameCondition"].is_object()&&result["bodyCondition"].is_null(),"名称词表预检条件无效")?;
            json!({"id":id,"name":name,"condition":condition("Words",vec![]),"matchCase":false,"nameOnly":true,"nameCondition":result["nameCondition"],"nameTextSource":source})
        }else{
            require(result["bodyCondition"].is_object()&&result["nameCondition"].is_null(),"正文词表预检条件无效")?;
            json!({"id":id,"name":name,"condition":result["bodyCondition"],"matchCase":false,"bodyTextSource":source})
        };
        let sample=result["sample"].as_array().ok_or("词表预检缺少示例")?.iter().take(5).map(|s|field(s,"text").unwrap_or("")).collect::<Vec<_>>().join(" · ");
        let message=format!("已检查 {entries} 行 · {} · 原文摘要 {}。确认后保存新规则。",sample,&sha[..12]);
        let mut draft=Draft::open(rule,true)?;
        draft.editable=false; // Single-name import is frozen until its first verified save.
        self.draft=Some(draft);self.import_pending=true;self.source_edit=None;Ok((entries,message))
    }
    fn preview_text_export(&self,id:&str,peer:&mut Peer)->Result<(Vec<WordListExportRow>,Vec<PendingTextExport>)>{
        self.clean()?;
        require(!self.conflict,"请重新读取规则后再导出词表")?;
        let rule=self.selected_saved(id)?;
        require(exportable(rule,"Name") || exportable(rule,"Content"),"当前规则没有可导出的词表条件")?;
        let token=self.token.as_ref().ok_or("请先读取已保存的规则")?;
        let parts=peer.call("previewRuleTextExport",json!({"ruleId":id,"expectedToken":token}))?;
        let mut rows=Vec::new();
        let mut sources=Vec::new();
        for (row,source) in rule_source::export_parts(rule,&parts)? {
            if let Some(source)=source {
                let kind=if row.part.kind_label=="名称词表" {"Name"} else {"Content"};
                sources.push(PendingTextExport{id:id.into(),kind,token:token.clone(),source});
            }
            rows.push(row);
        }
        Ok((rows,sources))
    }
    fn save_text_export(&self,export: &PendingTextExport,path:&Path,root:&Path,policy:&Policy,peer:&mut Peer)->Result<Value>{
        self.clean()?;
        self.selected_saved(&export.id)?;
        require(self.token.as_deref()==Some(&export.token),"规则目录已变化，请返回并重新读取规则")?;
        let folder=path.parent().and_then(Path::to_str).ok_or("请选择有效的保存位置")?;
        let name=path.file_name().and_then(|name|name.to_str()).ok_or("请选择有效的文件名")?;
        let dest=result_export::destination(root,policy,folder,name,result_export::Format::RuleText)?;
        let (token,_)=snapshot(peer.call("ruleSnapshot",json!({}))?)?;
        require(token==export.token,"规则目录已变化，请返回并重新读取规则")?;
        result_export::publish(dest,&AtomicBool::new(false),|file,_|{
            (&*file).write_all(&export.source.bytes)?;
            Ok(json!({"ruleId":export.id,"kind":export.kind,"bytes":export.source.bytes.len(),
                "sha256":export.source.sha256,"generated":export.source.generated}))
        })
    }
    fn open_source(&mut self, rule_id: &str, kind: SourceKind, line_endings: i32, peer: &mut Peer) -> Result<(String,String,String,WordListSourceSettings)>{
        self.source_edit = None;
        self.selection_export = None;
        self.clean()?;require(!self.conflict,"请重新读取规则后再编辑原文")?;
        let original = self.selected_saved(rule_id)?.clone();
        let kind = kind.protocol_name();
        require(source_editable(&original,kind),"当前条件没有可编辑的词表原文。")?;
        let request=json!({"ruleId":rule_id,"expectedToken":self.token,"kind":kind});
        let document=peer.call("openRuleTextEditor",request.clone())?;
        let source = &original[source_key(kind)];
        let (codec,text,preamble)=rule_source::open_text(source,&document,kind)?;
        let settings = rule_source::settings(source)?;
        let label=field(&document,"encoding")?.to_owned();let name=field(&original,"name")?.to_owned();
        self.source_edit=Some(SourceEdit{request,document,codec,preamble,original,line_endings});Ok((name,text,label,settings))
    }
    fn preview_source_selection(&mut self, request: SourceSelection, peer: &mut Peer, weak: &slint::Weak<SearchWindow>) {
        self.selection_export = None;
        let SourceSelection { revision, lines, changes, settings, cancel } = request;
        let mut issues = Vec::new();
        let result = (|| -> Result<_> {
            self.clean()?;
            require(!self.conflict, "请重新读取规则后再导出条目")?;
            let edit = self.source_edit.as_ref().ok_or("请先打开词表原文")?;
            require(edit.request["expectedToken"].as_str() == self.token.as_deref()
                && self.rules.iter().any(|rule| rule == &edit.original), "原文编辑对象已变化")?;
            let kind = field(&edit.request, "kind")?;
            let original = &edit.original[source_key(kind)];
            let mut payload = rule_source::edit_payload(&edit.request, edit.codec, changes, &settings)?;
            rule_source::apply_legacy_options(&mut payload, original, &settings);
            let reply = peer.preview_rule_text_selection(json!({"edit":payload,"lines":lines}), &cancel)?;
            require(reply["kind"] == kind, "词表预检用途不一致")?;
            for issue in reply["issues"].as_array().ok_or("词表预检缺少问题列表")? {
                issues.push(WordListEditorIssue {
                    line: issue["line"].as_i64().and_then(|line| i32::try_from(line).ok()).unwrap_or_default(),
                    column: issue["column"].as_u64().and_then(|n|i32::try_from(n).ok()).unwrap_or(0),
                    span: issue["spanLength"].as_u64().and_then(|n|i32::try_from(n).ok()).unwrap_or(-1),
                    reason: field(issue, "reason")?.into(),
                });
            }
            require(issues.is_empty(), "请修正勾选的条目后再导出。")?;
            let count = preview_entries(&reply, kind)?;
            require(count == lines.len() && reply["encoding"] == edit.document["encoding"], "勾选范围或词表编码发生变化")?;
            let source = &reply["source"];
            let bytes = rule_source::compatible_edit(original, source, edit.codec, edit.preamble, &settings, false)?;
            let title = field(&edit.original, "name")?;
            let presentation = rule_source::selection_presentation(&edit.original, &reply, &lines, title, kind)?;
            let export = PendingTextExport {
                id: field(&edit.original, "id")?.into(), kind: if kind == "Name" { "Name" } else { "Content" },
                token: field(&edit.request, "expectedToken")?.into(),
                source: rule_source::TextExport { bytes,
                    sha256: field(source, "sha256")?.to_ascii_uppercase(), generated: false },
            };
            Ok((presentation, export))
        })();
        let (presentation, message) = if cancel.load(Ordering::Acquire) {
            (WordListSelectionPreview::default(), String::new())
        } else { match result {
            Ok((presentation, export)) => {
                self.selection_export = Some((revision, export));
                (presentation, String::new())
            }
            Err(error) => (WordListSelectionPreview::default(), error.to_string()),
        }};
        post(weak, move |ui| ui.invoke_rule_source_selection_reply(revision, presentation, message.into(),
            ModelRc::new(VecModel::from(issues))));
    }
    fn edit_source(&mut self, changes: TextChanges, settings: WordListSourceSettings, operation: SourceOperation, peer: &mut Peer, root: &Path, weak: &slint::Weak<SearchWindow>) {
        use WordListEditorOutcome as Outcome;
        let report = |outcome, message: String| source_reply(weak, outcome, message, Vec::new());
        let attempt = (|| -> Result<_> {
            self.clean()?;
            require(!self.conflict, "请重新读取规则后再编辑原文")?;
            let edit = self.source_edit.as_ref().ok_or("请先打开词表原文")?;
            let id = field(&edit.original, "id")?;
            let kind = field(&edit.request, "kind")?;
            let current = self.draft.as_ref().filter(|draft| draft.original["id"] == id).ok_or("原文编辑对象已变化")?;
            require(edit.request["expectedToken"].as_str() == self.token.as_deref()
                && self.rules.iter().any(|r| r == &edit.original), "原文编辑对象已变化")?;
            let settings_only = matches!(&changes, TextChanges::Rows(rows) if rows.is_empty());
            let mut payload = rule_source::edit_payload(&edit.request, edit.codec, changes, &settings)?;
            rule_source::apply_legacy_options(&mut payload, &edit.original[source_key(kind)], &settings);
            let preview = match &operation {
                SourceOperation::Check(cancel) | SourceOperation::CheckPaste { cancel, .. }
                | SourceOperation::CheckReplace { cancel, .. } => {
                    peer.check_rule_text_edit(payload, cancel)?
                }
                SourceOperation::Save => peer.call("previewRuleTextEdit", payload)?,
            };
            require(preview["kind"] == kind, "词表预检用途不一致")?;
            let issues = preview["issues"].as_array().ok_or("词表预检缺少问题列表")?;
            if !issues.is_empty() {
                let rows = issues.iter().map(|issue| (
                    issue["line"].as_i64().and_then(|line| i32::try_from(line).ok()).unwrap_or_default(),
                    issue["column"].as_u64().and_then(|column| usize::try_from(column).ok()).filter(|&column| column > 0),
                    issue["spanLength"].as_u64().and_then(|n|i32::try_from(n).ok()).unwrap_or(-1),
                    issue["reason"].as_str().unwrap_or("请检查词表").to_owned(),
                )).collect::<Vec<_>>();
                return Ok(Err(rows));
            }
            let entries = preview_entries(&preview, kind)?;
            require(preview["encoding"] == edit.document["encoding"], "原文编码发生变化")?;
            rule_source::compatible_edit(&edit.original[source_key(kind)], &preview["source"], edit.codec, edit.preamble, &settings, settings_only)?;
            if kind == "Content" {
                require((preview["bodyCondition"]["type"] == "LegacyMatchedRows") == settings.count_matched_rows,
                    "正文词表的计数条件与设置不一致")?;
            }
            let mut updated = Draft::open(replace_source(&edit.original, &preview, kind)?, false)?;
            updated.domain(current.domain)?;
            require(updated.original[source_key(kind)]==preview["source"],"词表来源与检查结果不一致")?;
            Ok(Ok((updated, entries, kind.to_owned())))
        })();
        if let SourceOperation::CheckReplace { revision, cancel } = &operation {
            if cancel.load(Ordering::Acquire) { return; }
            let revision = *revision;
            let (approved, message, issues) = match attempt {
                Ok(Ok(_)) => (true, String::new(), Vec::new()),
                Ok(Err(issues)) => (false, "替换后有问题，请调整文字或勾选范围。".into(),
                    issues.into_iter().map(|(line, column, _, reason)| if line > 0 {
                        let line = super::rule_wordlist_editor::paste::grouped_count(line as usize);
                        let column = column.map_or_else(String::new, |column| {
                            let column = super::rule_wordlist_editor::paste::grouped_count(column);
                            format!("，第 {column} 列附近")
                        });
                        format!("第 {line} 行{column}：{reason}").into()
                    } else { reason.into() }).collect()),
                Err(error) => (false, error.to_string(), Vec::new()),
            };
            post(weak, move |ui| ui.invoke_rule_source_replace_reply(revision, approved, message.into(),
                ModelRc::new(VecModel::from(issues))));
            return;
        }
        if let SourceOperation::CheckPaste { revision, cancel } = &operation {
            if cancel.load(Ordering::Acquire) { return; }
            let revision = *revision;
            let (approved, message) = match attempt {
                Ok(Ok(_)) => (true, String::new()),
                Ok(Err(issues)) => {
                    let (line, _, _, reason) = issues.into_iter().next().expect("nonempty preview issues");
                    let message = if line > 0 {
                        let number = super::rule_wordlist_editor::paste::grouped_count(line as usize);
                        format!("词表第 {number} 行：{reason}")
                    } else { reason };
                    (false, message)
                }
                Err(error) => (false, error.to_string()),
            };
            post(weak, move |ui| ui.invoke_rule_source_paste_reply(revision, approved, message.into()));
            return;
        }
        if matches!(&operation, SourceOperation::Check(cancel) if cancel.load(Ordering::Acquire)) {
            report(Outcome::Cancelled, "已取消检查，修改仍未保存。".into());
            return;
        }
        let (mut draft, entries, kind) = match attempt {
            Ok(Ok(value)) => value,
            Ok(Err(issues)) => {
                source_reply(weak, Outcome::Failed, "请修正下列内容。选择带行号的问题可定位。".into(),
                    issues);
                return;
            }
            Err(error) => {
                report(if self.conflict { Outcome::Stale } else { Outcome::Failed }, error.to_string());
                return;
            }
        };
        let id = draft.original["id"].clone();
        if matches!(operation, SourceOperation::Check(_)) {
            let _ = evidence(root, "rule-source-preview", &json!({"entries":entries,"ruleId":id,"kind":kind}));
            report(Outcome::Checked, "检查通过，可以保存。".into());
            return;
        }
        let mut rules = self.rules.clone();
        let Some(rule) = rules.iter_mut().find(|rule| rule["id"] == id) else {
            report(Outcome::Stale, "规则已变化，请重新读取后再编辑。".into());
            return;
        };
        *rule = draft.original.clone();
        if let Err(error) = self.write_verified_rules(&rules, true, true, peer) {
            self.render(weak);
            let uncertain = error.is::<UnconfirmedRuleWrite>();
            let message = if uncertain {
                "保存结果无法确认。请复制需要保留的修改，关闭后重新打开软件核对词表。".into()
            } else { error.to_string() };
            report(if uncertain { Outcome::Unknown } else { Outcome::Stale }, message);
            return;
        }
        draft.original = self.rules.iter().find(|rule| rule["id"] == id).expect("verified rule write").clone();
        self.draft = Some(draft);
        self.source_edit = None;
        self.render(weak);
        self.message(weak, "词表已保存并重新读取确认。");
        let _ = evidence(root, "rule-source-saved", &json!({"ruleId":id,"kind":kind,"entries":entries,"readback":true}));
        report(Outcome::Saved, String::new());
    }
    pub(super) fn execute(&mut self,action:Action,peer:&mut Peer,root:&Path,data:&Path,policy:&super::search_scope::Policy,line_endings:i32,weak:&slint::Weak<SearchWindow>)->Result<()>{
        if matches!(&action, Action::Load | Action::Discard | Action::DiscardTo(_) | Action::Save(..)) {
            self.list_filter.refresh(data);
            super::file_list_journal::publish(data,weak);
        }
        let reset_inline=matches!(&action,Action::Discard|Action::DiscardTo(_)|Action::Save(..));
        let checking = matches!(&action,Action::CheckInputs(..));
        let part_focus=match &action{
            Action::FullPart(_,_,op,_)=>if op=="remove"{2}else{1},
            _=>0,
        };
        let switched = matches!(&action, Action::Select(_) | Action::DiscardTo(_) | Action::Save(_, Some(_)));
        match action{
            Action::ResolveConflict(id,copy,form)=>{
                match self.resolve_conflict(&id,copy,form,peer,data,weak){
                    Ok(true)=>{
                        post(weak,|ui|ui.set_inline_dirty(false));
                        self.render(weak);
                        self.message(weak,if copy{"已复制当前编辑，请检查后保存为新规则集。"}else{"已重新载入规则。"});
                        post(weak,move|ui|{ui.invoke_reveal_selected_rule();ui.set_focus_rule_name(copy);});
                    }
                    Ok(false)=>self.message(weak,"已取消，当前编辑已保留。"),
                    Err(error)=>self.message(weak,&error.to_string()),
                }
                return Ok(());
            }
            Action::Load|Action::Discard=>{
                if matches!(action,Action::Load)&&self.token.is_some(){self.render(weak);return Ok(());}
                let value=peer.call("ruleSnapshot",json!({}))?;
                if matches!(action,Action::Load) { self.open_catalog(value)?; }
                else { self.load(value)?; }
                evidence(root,"rules-loaded",&json!({"count":self.rules.len(),"rules":self.rules}))?;
            }
            Action::DiscardTo(id) => {
                if let Err(error) = peer.call("ruleSnapshot", json!({})).and_then(|value| self.load_target(value, Some(&id))) {
                    self.message(weak, &error.to_string());
                    super::status(weak, error.to_string());
                    return Ok(());
                }
            }
            Action::Import(import)=>{
                match self.prepare_import(&import,root,policy,peer){
                    Ok((entries,message))=>{
                        evidence(root,"rule-import-preview",&json!({"entries":entries,"kind":if import.is_name{"Name"}else{"Content"},"ruleId":self.draft.as_ref().unwrap().original["id"]}))?;
                        self.message(weak,&message);post(weak,|u|{u.set_rule_import_open(false);u.set_rule_import_text("".into());u.set_rule_import_path("".into());u.set_rule_pane(1);});
                    }
                    Err(e)=>{self.message(weak,&e.to_string());return Ok(());}
                }
            }
            Action::OpenSource { rule_id, kind } => match self.open_source(&rule_id, kind, line_endings, peer){
                Ok((name,text,label,settings))=>{
                    let source = self.source_edit.as_ref().expect("opened word-list source");
                    let _ = evidence(root,"rule-source-open",&json!({"ruleId":rule_id,"kind":kind.protocol_name(),"encoding":label,"sha256":source.document["sha256"]}));
                    let name_source = matches!(kind, SourceKind::Name);
                    let subject = trial::subject(&source.original, name_source);
                    let sources=super::WordListTrialSources{
                        file_name:!name_source&&source.original["condition"]["includeFileName"]==true,
                        folder:!name_source&&source.original["condition"]["includeFolderPath"]==true,
                    };
                    post(weak, move |ui| ui.invoke_show_rule_source(format!("{name} · {label}").into(), text.into(), name_source, settings, subject.into(), sources));
                }
                Err(e)=>{self.message(weak,&e.to_string());return Ok(());}
            },
            Action::TrialSourceRow(request) => {
                let result = self.source_edit.as_ref().filter(|source| source.request["expectedToken"].as_str() == self.token.as_deref())
                    .ok_or_else(|| "原文编辑对象已变化，请重新打开。".into())
                    .and_then(|source| trial::evaluate(peer, &source.request, &source.original, source.line_endings, &request));
                if !request.cancel.load(Ordering::Acquire) {
                    let result = result.unwrap_or_else(|error| WordListTrialResult { status: error.to_string().into(), ..Default::default() });
                    post(weak, move |ui| ui.invoke_rule_source_trial_reply(request.revision, result));
                }
            }
            Action::TrialExampleFile(request) => {
                let result = self.source_edit.as_ref().filter(|source| source.request["expectedToken"].as_str() == self.token.as_deref())
                    .ok_or_else(|| "原文编辑对象已变化，请重新打开。".into())
                    .and_then(|source| trial::example_file(peer, &source.request, &source.original, source.line_endings, &request, root, policy));
                let (loaded, [positive, negative], status) = match result {
                    Ok(Some(samples)) => (true, samples, "样例已载入，请点击「验证样例」。".into()),
                    Ok(None) => (false, Default::default(), "已另存样例和预期结果。".into()),
                    Err(error) => (false, Default::default(), error.to_string()),
                };
                post(weak, move |ui| ui.invoke_rule_source_trial_file_reply(request.revision, loaded, positive, negative, status.into()));
            }
            Action::TrialExampleCollection(request) => {
                let result = self.source_edit.as_ref().filter(|source| source.request["expectedToken"].as_str() == self.token.as_deref())
                    .ok_or_else(|| "原文编辑对象已变化，请重新打开。".into())
                    .and_then(|source| examples::process(peer, &source.request, &source.original, source.line_endings, &request, root, policy))
                    .and_then(|result| Ok(serde_json::to_string(&result)?));
                let (reply, error) = match result {
                    Ok(reply) => (reply, String::new()), Err(error) => (String::new(), error.to_string()),
                };
                post(weak, move |ui| ui.invoke_rule_source_examples_reply(request.revision, reply.into(), error.into()));
            }
            Action::VisualSourceRow(request) => {
                let result = self.source_edit.as_ref().filter(|source| source.request["expectedToken"].as_str() == self.token.as_deref())
                    .ok_or_else(|| "原文编辑对象已变化，请重新打开。".into())
                    .and_then(|source| visual::preview(peer, &source.request, &source.original, &request))
                    .and_then(|reply| Ok(serde_json::to_string(&reply)?));
                if !request.cancel.load(Ordering::Acquire) {
                    let (reply, error) = match result {
                        Ok(reply) => (reply, String::new()),
                        Err(error) => (String::new(), error.to_string()),
                    };
                    post(weak, move |ui| ui.invoke_rule_source_visual_reply(request.revision, reply.into(), error.into()));
                }
                return Ok(());
            }
            Action::ReadLegacySourceSettings(path) => {
                let result = (|| -> Result<String> {
                    require(self.source_edit.as_ref().is_some_and(|source| {
                        source.request["expectedToken"].as_str() == self.token.as_deref()
                    }), "原文编辑对象已变化，请重新打开。")?;
                    let file = super::wordlist_legacy_picker::checked_file(&path, root, policy)?;
                    let response = peer.call("readLegacyWordListSettings", json!(file))?;
                    require(response.is_object(), "旧设置结果无法确认。")?;
                    Ok(serde_json::to_string(&response)?)
                })();
                let (reply, error) = match result {
                    Ok(reply) => (reply, String::new()),
                    Err(error) => (String::new(), error.to_string()),
                };
                post(weak, move |ui| ui.invoke_rule_source_legacy_reply(reply.into(), error.into()));
                return Ok(());
            }
            Action::EditSource { changes, settings, operation } => {
                self.edit_source(changes, settings, operation, peer, root, weak);
                return Ok(());
            }
            Action::CancelSource => {
                self.source_edit = None;
                self.selection_export = None;
                source_reply(weak, WordListEditorOutcome::Closed, String::new(), Vec::new());
                return Ok(());
            }
            Action::PreviewSourceSelection(request) => {
                self.preview_source_selection(request, peer, weak);
                return Ok(());
            }
            Action::SaveSourceSelection(revision, path) => {
                let result = (|| -> Result<_> {
                    let (_, export) = self.selection_export.as_ref().filter(|(current, _)| *current == revision)
                        .ok_or("请重新检查要导出的条目")?;
                    let receipt = self.save_text_export(export, &path, root, policy, peer)?;
                    let _ = evidence(root, "rule-selection-txt-exported", &receipt);
                    Ok(())
                })();
                let (file, message) = match result {
                    Ok(()) => { self.selection_export = None; (path.to_string_lossy().into_owned(), String::new()) }
                    Err(error) => (String::new(), format!("保存失败。{error}")),
                };
                post(weak, move |ui| ui.invoke_rule_source_selection_saved(revision, file.into(), message.into()));
                return Ok(());
            }
            Action::OpenTextExport(revision,id)=>{
                self.text_export=None;
                let (rows,status)=match self.preview_text_export(&id,peer){
                    Ok((rows,source))=>{self.text_export=Some((revision,source));(rows,String::new())},
                    Err(error)=>(Vec::new(),error.to_string()),
                };
                post(weak,move|ui|ui.invoke_rule_text_export_ready(revision,id.into(),ModelRc::new(VecModel::from(rows)),status.into()));
                return Ok(());
            }
            Action::SaveTextExport(revision,kind,path)=>{
                let result=self.text_export.as_ref().filter(|(current,_)|*current==revision)
                    .and_then(|(_,exports)|exports.iter().find(|export|export.kind==kind))
                    .ok_or_else(|| "请先核对要保存的词表".into())
                    .and_then(|export|self.save_text_export(export,&path,root,policy,peer));
                let (file,message)=match result {
                    Ok(receipt)=>{
                        if let Some((_,exports))=&mut self.text_export{exports.retain(|source|source.kind!=kind);}
                        let _=evidence(root,"rule-txt-exported",&receipt);
                        (path.to_string_lossy().into_owned(),String::new())
                    }
                    Err(error)=>(String::new(),format!("保存失败。{error}")),
                };
                post(weak,move|ui|ui.invoke_rule_text_export_saved(revision,file.into(),message.into()));
                return Ok(());
            }
            Action::Blank { save, discard } => {
                if let Some(form)=save {
                    let before=self.confirmed_save;
                    self.execute(Action::Save(form,None),peer,root,data,policy,line_endings,weak)?;
                    if before==self.confirmed_save || self.conflict || self.clean().is_err() {return Ok(());}
                }
                self.new_template(discard)?;
                post(weak,|ui|{
                    ui.invoke_reveal_selected_rule();
                    ui.set_rule_pane(1);
                    ui.set_focus_rule_name(true);
                    ui.set_rule_status("".into());
                });
            }
            Action::CopySaved { id, save, discard } => {
                if let Some(form) = save {
                    let before=self.confirmed_save;
                    self.execute(Action::Save(form, None), peer, root, data, policy, line_endings, weak)?;
                    if before==self.confirmed_save{return Ok(());}
                }
                if !discard && self.clean().is_err() { return Ok(()); }
                if let Err(error) = self.copy_saved(&id, data, peer) {
                    self.message(weak, &error.to_string());
                    return Ok(());
                }
                self.message(weak, "已复制规则集，检查后保存。");
                post(weak, |ui| { ui.invoke_reveal_selected_rule(); ui.set_focus_rule_name(true); });
            }
            Action::DeleteSaved(id) => {
                let deleted = (|| -> Result<()> {
                    self.selected_saved(&id)?;
                    require(!self.conflict, "规则已变化，请重新读取再删除。")?;
                    let rules = self.rules.iter().filter(|rule| rule["id"] != id).cloned().collect::<Vec<_>>();
                    self.write_verified_rules(&rules, true, true, peer)
                })();
                if let Err(error) = deleted {
                    self.message(weak, &error.to_string());
                    let conflict = self.conflict;
                    post(weak, move |ui| ui.set_rule_conflict(conflict));
                    return Ok(());
                }
                self.draft = None;
                self.import_pending = false;
                self.source_edit = None;
                self.text_export = None;
                evidence(root, "rule-deleted", &json!({"ruleId":id,"readback":true}))?;
                self.message(weak, "已删除规则集。已完成的扫描记录保留。");
            }
            Action::Save(f,target)=>{
                let show_switch_error = |message: &str| {
                    if switched { super::status(weak, message.to_owned()); }
                };
                if self.conflict{self.message(weak,"规则版本已变化。请保留当前输入，确认后放弃修改并重新加载。");return Ok(());}
                let next = if let Some(id) = target {
                    let next = self.rules.iter().find(|rule| rule["id"] == id)
                        .ok_or_else(|| "该规则已不存在，请重新选择。".into())
                        .and_then(|rule| Draft::open(rule.clone(), false));
                    match next {
                        Ok(draft) => Some(draft),
                        Err(error) => { show_switch_error(&error.to_string()); self.message(weak, &error.to_string()); return Ok(()); }
                    }
                } else { None };
                let pending=self.import_pending;
                let captured=f.clone();
                let reference=self.draft.as_ref().is_some_and(|d|d.reference_pending);
                let organization = self.draft.as_ref().and_then(|draft| draft.copied_organization.clone());
                let inline=if let Some(input)=f.organization.clone(){
                    let id=field(&self.draft.as_ref().ok_or("请选择规则集")?.original,"id")?;
                    let observed=organization.clone().or_else(||self.list_filter.organization(id));
                    match input.validate(id,observed.as_ref()){
                        Ok(value)=>Some((input,value)),
                        Err(error)=>{
                            input.report(weak,observed,false,error.to_string());
                            return Ok(());
                        }
                    }
                }else{None};
                let candidate=(||->Result<Value>{
                    let d=self.draft()?;
                    if pending { return Ok(d.original.clone()); }
                    if (reference || organization.is_some()) && !d.editable {
                        require(!f.name.trim().is_empty() && f.name.encode_utf16().count() <= 100, "请输入有效规则名称")?;
                        let mut copy = d.original.clone();
                        copy["name"] = json!(f.name);
                        return Ok(copy);
                    }
                    d.apply(f)?;
                    d.value()
                })();
                let value=match candidate{Ok(v)=>v,Err(e)=>{show_switch_error(&e.to_string());self.message(weak,&e.to_string());return Ok(())}};
                let original=&self.draft.as_ref().ok_or("请先选择规则集。")?.original;
                if !confirm_text_loss(weak,original,&value,captured,false){
                    show_switch_error("规则修改尚未保存。");
                    self.message(weak,"规则修改尚未保存。");
                    return Ok(());
                }
                let source_aware=pending || reference || organization.is_some() || text_sources(original);
                let mut rules=self.rules.clone();
                if pending{
                    let exists=rules.iter().any(|r|r["id"]==value["id"]);
                    require(!exists,"词表保存对象已变化")?;
                }
                let result = (|| -> Result<()> {
                    let position = rules.iter().position(|rule| rule["id"] == value["id"]);
                    if let Some(info) = &organization {
                        require(position.is_none(), "规则副本标识已存在，请重新复制。")?;
                        super::rule_organization::prepare_rule_copy(data, field(&value, "id")?, info)?;
                    }
                    if let Some(index) = position { rules[index] = value.clone(); } else { rules.push(value.clone()); }
                    self.write_verified_rules(&rules, source_aware, source_aware, peer)
                })();
                if let Err(error) = result {
                    let message = error.to_string();
                    show_switch_error(&message);
                    self.message(weak, &message);
                    let conflict = self.conflict;
                    post(weak, move |ui| ui.set_rule_conflict(conflict));
                    return Ok(());
                }
                // The exact readback was confirmed. Keep the same editing
                // domain, node keys, selection and raw inputs after saving.
                let current=self.rules.iter().find(|r|r["id"]==value["id"]).ok_or("Saved rule absent")?.clone();
                let draft=self.draft()?;
                draft.name=field(&current, "name")?.to_owned();
                if pending{draft.editable=editable(&current);}
                draft.original=current;draft.reference_pending=false;draft.dirty=false;draft.copied_organization=None;self.import_pending=false;
                if let Some((input,settings))=inline {
                    if let Err(error)=self.list_filter.store_inline(data,input.clone(),settings){
                        self.list_filter.refresh(data);
                        self.render(weak);
                        let notice=format!("规则集已保存，分组、标记和启停设置尚未确认。当前输入已保留。{error}");
                        let latest=self.list_filter.organization(field(&value,"id")?);
                        input.report(weak,latest,true,notice);
                        return Ok(());
                    }
                }else if organization.is_some(){self.list_filter.refresh(data);}
                if let Some(next) = next { self.draft = Some(next); }
                evidence(root,"rule-saved",&json!({"rule":value,"count":self.rules.len(),"readback":true}))?;
                self.confirmed_save=self.confirmed_save.wrapping_add(1);
                self.message(weak,"规则已保存并重新读取确认");
            }
            other=>{
                if let Err(e)=self.local(other){self.message(weak,&e.to_string());return Ok(());}
            }
        }
        if reset_inline {post(weak,|u|u.set_inline_dirty(false));}
        self.render(weak);
        if checking && self.draft.as_ref().and_then(|d|d.check.as_ref()).is_some_and(|c|c.first.is_some()) {
            post(weak, |ui| ui.invoke_reveal_input_error());
        }
        if part_focus!=0 {post(weak,move|ui|ui.set_full_part_focus(part_focus));}
        if switched { post(weak, |ui| ui.invoke_reveal_selected_rule()); }
        Ok(())
    }
    fn message(&self,weak:&slint::Weak<SearchWindow>,message:&str){let m=message.to_owned();post(weak,move|u|u.set_rule_status(m.into()));}
    pub(super) fn refresh_list(&mut self, data: &Path, weak: &slint::Weak<SearchWindow>) {
        self.list_filter.refresh(data);
        let editing=self.draft.as_ref().and_then(|d|d.original["id"].as_str()).unwrap_or_default().to_owned();
        let info=self.draft.as_ref().and_then(|draft|draft.copied_organization.clone())
            .or_else(||self.list_filter.organization(&editing));
        post(weak,move|ui|if ui.get_rule_id().as_str()==editing.as_str(){
            super::rule_organization::Inline::show(&ui,info,false);
        });
        self.render_list(weak);
    }

    pub(super) fn filter_list(&mut self, search: &str, group: Option<String>, weak: &slint::Weak<SearchWindow>) {
        self.list_filter.set(search, group);
        self.publish_list(weak, Some(search.to_owned()));
    }

    pub(super) fn batch_enabled(&mut self, data: &Path, token: &str, ids: &[String], enabled: bool,
                                latest: Value) -> Result<()> {
        let (current, rules) = snapshot(latest)?;
        let changed = "规则集或当前列表已变化，请重新选择。";
        require(self.token.as_deref() == Some(token) && token == current && same_rules(&self.rules, &rules), changed)?;
        let (rows, ..) = self.list_filter.view(&self.rules, "");
        let visible = rows.iter().map(|row| row.key.as_str()).collect::<std::collections::BTreeSet<_>>();
        require(!ids.is_empty() && ids.iter().all(|id| visible.contains(id.as_str())), changed)?;
        self.list_filter.batch(data, ids, enabled)
    }

    fn render_list(&mut self, weak: &slint::Weak<SearchWindow>) {
        self.publish_list(weak, None);
    }

    fn publish_list(&mut self, weak: &slint::Weak<SearchWindow>, requested: Option<String>) {
        let editing = self.draft.as_ref().and_then(|d| d.original["id"].as_str()).unwrap_or_default();
        let (rows, index, groups, group, count) = self.list_filter.view(&self.rules, editing);
        // 菜单针对所点规则。筛选后按 ID 对应，不能借用当前编辑项的可用性。
        let saved: std::collections::HashMap<_, _> = self.rules.iter()
            .filter_map(|rule| Some((rule["id"].as_str()?, rule))).collect();
        let rows: Vec<_> = rows.into_iter().map(|row| {
            let rule = saved.get(row.key.as_str());
            super::RuleCatalogRow {
                key: row.key, name: row.name, detail: row.detail,
                name_source: rule.is_some_and(|r| source_editable(r, "Name")),
                body_source: rule.is_some_and(|r| source_editable(r, "Content")),
                file_list: rule.is_some_and(|r| r["bodyFileListSnapshot"].is_string()),
                can_export: rule.is_some_and(|r| exportable(r, "Name") || exportable(r, "Content")),
            }
        }).collect();
        let token = self.token.clone().unwrap_or_default();
        let empty_catalog = !token.is_empty() && self.rules.is_empty();
        let available = self.list_filter.available() && !token.is_empty();
        post(weak, move |u| {
            // An edit during a filter queues the newest query in Slint.
            // Never drop updates from a save, reload or batch operation.
            if requested.as_deref().is_some_and(|q| q != u.get_rule_list_search().as_str()) {
                return;
            }
            u.set_batch_token(token.into());
            u.set_batch_available(available);
            // Keep the existing list and combo delegates when the same rows
            // match a different search term. Selection and warnings may change.
            if !u.get_rule_list().iter().eq(rows.iter().cloned()) {
                u.set_rule_list(ModelRc::new(VecModel::from(rows)));
            }
            u.set_rule_list_index(index);
            let current=u.get_rule_list_groups();
            if current.row_count()!=groups.len() || current.iter().zip(&groups).any(|(old,new)| old.as_str()!=new.as_str()) {
                u.set_rule_list_groups(ModelRc::new(VecModel::from(groups.into_iter().map(slint::SharedString::from).collect::<Vec<_>>())));
            }
            u.set_rule_list_group(group);
            u.set_rule_catalog_empty(empty_catalog);
            u.set_rule_list_count(count.into());
        });
    }

    fn render(&mut self,weak:&slint::Weak<SearchWindow>){
        self.render_list(weak);
        let mut outline_entries = self.draft.as_ref().map(|d|outline::entries(d.active())).unwrap_or_default();
        let mut fragments=Vec::with_capacity(outline_entries.len());
        if let Some(d)=&self.draft{full::fragment_rows(d.active(),&mut fragments);}
        debug_assert_eq!(fragments.len(),outline_entries.len());
        let (before,fragment,after)=self.draft.as_ref().and_then(|d|d.active().find(d.selected))
            .filter(|n|matches!(n.kind(),"Pattern"|"VisualPattern")).map(outline::fragments).unwrap_or_default();
        let mut input_summary=String::new();
        if let Some(check)=self.draft.as_ref().and_then(|d|d.check.as_ref()) {
            input_summary=if check.errors.is_empty() {"输入已检查".into()} else {format!("{} 项待修正",check.errors.len())};
            for row in &mut outline_entries {
                if let Some((label,message))=row.key.parse().ok().and_then(|key|check.issue(key)) {
                    row.issue=label.into();
                    row.message=message.into();
                }
            }
        }
        let mut structure=vec![];
        let (key,id,name,raw,kind,case,all,whole,edit,dirty,can_remove,argument,end,choice,separate,name_case,full_path,name_domain,has_name,name_only)=if let Some(d)=&self.draft{
            d.active().rows(0,&mut structure);
            let n=d.active().find(d.selected).expect("selected node exists");
            (d.selected.to_string(),d.original["id"].as_str().unwrap_or("").to_owned(),d.name.clone(),n.raw.clone(),n.kind().to_owned(),d.case,n.original["requireAll"]==true,n.original["wholeWords"]==true,d.editable,d.dirty,
                d.active().parent(d.selected).is_some_and(|p|matches!(p.kind(),"All"|"Any")&&p.children.len()>1),
                n.argument.clone(),n.end.clone(),n.choice.clone(),n.separate,d.name_case,d.full_path,d.domain==Domain::Name,d.name_root.is_some(),d.name_only)
        }else{(String::new(),String::new(),String::new(),String::new(),String::new(),false,false,false,false,false,false,String::new(),String::new(),"Similar".into(),false,false,false,false,false,false)};
        let (parts,part_key,part_text,pattern_start,pattern_end,hashes,across_lines)=if let Some(d)=&self.draft{
            let n=d.active().find(d.selected).expect("selected node exists");
            let visual=n.kind()=="VisualPattern";let parts=if visual{&n.original["visualPattern"]["parts"]}else{&n.original["parts"]};
            let rows=parts.as_array().into_iter().flatten().enumerate().map(|(i,p)|Row{
                key:i.to_string().into(),name:if visual{visual_label(p["kind"].as_str().unwrap_or(""))}else{name_part_label(p["type"].as_str().unwrap_or(""))}.into(),
                detail:if visual{format!("{} · {}–{}",p["text"].as_str().unwrap_or(""),p["minimum"],p["maximum"])}else{p["text"].as_str().unwrap_or("").to_owned()}.into(),badge:"".into()}).collect::<Vec<_>>();
            (rows,n.part.to_string(),parts[n.part]["type"]=="Text"||parts[n.part]["kind"]=="Literal",n.original["fromStart"]==true,n.original["toEnd"]==true,hash_flags(&n.original),n.original["visualPattern"]["acrossLines"]==true)
        }else{(vec![],String::new(),false,false,false,[false;4],false)};
        let conflict=self.conflict;let import_pending=self.import_pending;
        let body_hash=self.draft.as_ref().is_some_and(|d|d.root.kind()=="FileHash");
        let live_scope=self.draft.as_ref().map(|d|d.scope.clone()).unwrap_or_default();
        let root_kind=self.draft.as_ref().map(|d|d.root.kind().to_owned()).unwrap_or_default();
        let reference_scope=self.draft.as_ref().and_then(|d|with_scope(&d.root.original,&d.scope).ok())
            .map(|body|text_import::reference::scope(&body)).unwrap_or_default();
        let reference_pending=self.draft.as_ref().is_some_and(|d|d.reference_pending);
        let word_seed=self.draft.as_ref().filter(|d|d.editable)
            .and_then(|d|d.active().find(d.selected)).filter(|n|n.kind()=="WordList")
            .map(|n|n.original.to_string()).unwrap_or_default();
        let hash_seed=self.draft.as_ref().filter(|d|d.editable && d.domain==Domain::Body &&
            d.root.key==d.selected && d.root.kind()=="FileHash").map(|d|d.root.original["fileHash"].to_string()).unwrap_or_default();
        let reference=self.draft.as_ref().and_then(|draft|draft.active().find(draft.selected))
            .and_then(|node|temporary_sources::Source::in_content(&node.original).ok().flatten())
            .filter(|source| source.reference_path().is_some()).map(|source|source.label()).unwrap_or_default();
        let selected = self.rules.iter().find(|rule| rule["id"] == id);
        let has_list = selected.is_some_and(|r| r["bodyFileListSnapshot"].is_string());
        let saved_name = selected.and_then(|rule| rule["name"].as_str()).unwrap_or("").to_owned();
        let can_name_source = selected.is_some_and(|rule| source_editable(rule,"Name"));
        let can_body_source = selected.is_some_and(|rule| source_editable(rule,"Content"));
        let can_export = selected.is_some_and(|rule| exportable(rule,"Name") || exportable(rule,"Content"));
        let metadata=self.draft.as_ref().and_then(|d|d.copied_organization.clone())
            .or_else(||self.list_filter.organization(&id));
        let copy_draft = self.draft.as_ref().is_some_and(|draft| draft.copied_organization.is_some());
        let operations=self.draft.as_ref().map(Draft::operations).unwrap_or_default();
        let help=self.draft.as_ref().map(|d|d.operation_help(&operations)).unwrap_or_default();
        let (parent,path,count)=self.draft.as_ref().map(|d|d.active().heading(d.selected)).unwrap_or_default();
        let moving=self.draft.as_ref().and_then(Draft::move_source).and_then(|(source,number)|{
            structure.iter().find(|row|row.key.as_str()==source.as_str())
                .map(|row|format!("移动 {number} · {}：",row.badge))
        }).unwrap_or_default();
        let title=structure.iter().find(|row|row.key.as_str()==key.as_str())
            .map(|row|format!("{}{count}",row.badge)).unwrap_or_default();
        post(weak,move|u|{
            u.set_rule_word_seed(word_seed.into());
            u.set_rule_hash_seed(hash_seed.into());
            u.set_rule_move_hint(moving.into());
            u.set_rule_parent(parent.into());
            u.set_rule_path(path.into());
            u.set_rule_title(title.into());
            u.set_structure_help(ModelRc::new(VecModel::from(help)));
            u.set_structure_actions(ModelRc::new(VecModel::from(operations.to_vec())));
            u.set_rule_has_file_list(has_list);
            u.set_rule_saved_name(saved_name.into());
            u.set_rule_copy_draft(copy_draft);
            u.set_rule_can_export(can_export);
            u.set_fragment_before(before.into());u.set_fragment_current(fragment.into());u.set_fragment_after(after.into());
            u.set_input_summary(input_summary.into());
            let lists=fragments.into_iter().map(|parts|crate::FullPartList{
                parts:if parts.is_empty(){Default::default()}else{ModelRc::new(VecModel::from(parts))}
            }).collect::<Vec<_>>();
            u.set_full_part_models(ModelRc::new(VecModel::from(lists)));
            u.set_outline_entries(ModelRc::new(VecModel::from(outline_entries)));
            u.set_rule_structure(ModelRc::new(VecModel::from(structure)));
            super::rule_organization::Inline::show(&u,metadata,u.get_rule_id().as_str()!=id.as_str());
            u.set_rule_key(key.into());u.set_rule_id(id.into());u.set_rule_name(name.into());u.set_rule_words(raw.into());u.set_rule_kind(kind.into());
            u.set_rule_reference_caption(reference.into());
            u.set_rule_case(case);u.set_rule_all(all);u.set_rule_whole(whole);u.set_rule_editable(edit);u.set_rule_content_dirty(dirty);u.set_rule_remove(can_remove && operations[4]);u.set_rule_conflict(conflict);
            u.set_rule_argument(argument.into());u.set_rule_end(end.into());u.set_rule_choice(choice.into());u.set_rule_separate(separate);
            u.set_rule_name_case(name_case);u.set_rule_full_path(full_path);u.set_rule_name_domain(name_domain);u.set_rule_has_name(has_name);u.set_rule_name_only(name_only);
            u.set_rule_parts(ModelRc::new(VecModel::from(parts)));u.set_rule_part_key(part_key.into());u.set_rule_part_text(part_text);
            u.set_rule_pattern_start(pattern_start);u.set_rule_pattern_end(pattern_end);
            u.set_rule_across_lines(across_lines);
            u.set_rule_import_pending(import_pending);u.set_reference_pending(reference_pending);u.set_reference_scope(reference_scope.into());
            u.set_rule_scope_text_only(matches!(root_kind.as_str(),"Near"|"LineRange"|"VisualPattern"));
            let scope=crate::RuleBodyScope{file_name:live_scope.file_name,folder:live_scope.folder,per_line:live_scope.per_line,
                limit_lines:live_scope.limit_lines,first:live_scope.first.into(),last:live_scope.last.into()};
            u.set_rule_scope_base(scope.clone());
            u.set_rule_scope(scope);u.set_rule_body_hash(body_hash);
            u.set_rule_can_name_source(can_name_source);
            u.set_rule_can_body_source(can_body_source);
            u.set_rule_hash_md5(hashes[0]);u.set_rule_hash_sha1(hashes[1]);u.set_rule_hash_sha256(hashes[2]);u.set_rule_hash_sha512(hashes[3]);
        });
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn temporary_conditions_keep_host_rule_defaults_through_save() {
        let digest = "A".repeat(64);
        let reference = json!({"path":r"C:\qa\words.txt","encoding":"Automatic","matchWholeName":true,"previewSha256":null});
        let cases = [
            (json!({"type":"Words","words":["alpha"],"requireAll":true,"wholeWords":false}),
             json!({"type":"Words","words":["alpha"],"children":[],"requireAll":true,"wholeWords":false,"wordList":null,"wordListSource":null})),
            (json!({"type":"Near","words":["alpha","beta"],"maximumGap":1,"wholeWords":true,"separateNearTerms":false}),
             json!({"type":"Near","words":["alpha","beta"],"children":[],"maximumGap":1,"requireAll":false,"wholeWords":true,"wordList":null,"wordListSource":null})),
            (json!({"type":"WordList","wordList":reference}),
             json!({"type":"WordList","words":[],"children":[],"requireAll":false,"wholeWords":false,"wordList":reference,"wordListSource":null})),
            (json!({"type":"FileHash","fileHash":{"algorithms":["Sha256"],"source":"Values","values":[digest]}}),
             json!({"type":"FileHash","words":[],"children":[],"requireAll":false,"wholeWords":false,"wordList":null,"wordListSource":null,
                    "fileHash":{"algorithms":["Sha256"],"source":"Values","values":[digest],"reference":null,"snapshot":null}})),
            (json!({"type":"FileHash","fileHash":{"algorithms":["Sha256"],"source":"SampleFile","values":[],"reference":reference}}),
             json!({"type":"FileHash","words":[],"children":[],"requireAll":false,"wholeWords":false,"wordList":null,"wordListSource":null,
                    "fileHash":{"algorithms":["Sha256"],"source":"SampleFile","values":[],"reference":reference,"snapshot":null}})),
        ];
        for (compact, expected) in cases {
            let condition = rule_condition_from_temporary(compact).unwrap();
            let draft = Draft::open(json!({"id":"test","name":"new","condition":condition,"matchCase":false}), true).unwrap();
            assert_eq!(draft.value().unwrap()["condition"], expected);
        }
    }
    #[test]fn joint_choice_requires_current_catalog_and_retains_order(){
        let make=|id:&str|json!({"id":id,"name":id,"condition":{"type":"Words","words":[id]},"matchCase":true,"bodyTextSource":{"fixture":true}});
        let original=json!({"token":"A".repeat(64),"rules":[make("b"),make("a"),make("c")]});
        let mut joint=Joint::from_snapshot(original.clone()).unwrap();
        assert!(joint.confirmed(original.clone()).is_err());
        joint.set("a",true).unwrap();joint.set("b",true).unwrap();
        assert!(joint.set("missing",true).is_err());assert_eq!(joint.count(),2);
        let rules=joint.confirmed(original.clone()).unwrap();
        assert_eq!(rules.iter().map(|r|r["id"].as_str().unwrap()).collect::<Vec<_>>(),vec!["b","a"]);
        assert!(rules[0].get("bodyTextSource").is_none());assert_eq!(rules[0]["matchCase"],true);
        let mut changed=original.clone();changed["rules"][0]["matchCase"]=json!(false);
        assert!(joint.confirmed(changed).is_err());
        let mut changed=original;changed["token"]=json!("B".repeat(64));
        assert!(joint.confirmed(changed).is_err());
    }
    pub(super) fn form(d:&Draft)->Form{let n=d.active().find(d.selected).unwrap();Form{scope:d.scope.clone(),organization:None,patches:vec![],key:d.selected.to_string(),name:d.name.clone(),words:n.raw.clone(),match_case:d.case,require_all:n.original["requireAll"]==true,whole_words:n.original["wholeWords"]==true,argument:n.argument.clone(),end:n.end.clone(),choice:n.choice.clone(),separate:n.separate,name_case:d.name_case,full_path:d.full_path,pattern_start:n.original["fromStart"]==true,pattern_end:n.original["toEnd"]==true,hashes:hash_flags(&n.original),across_lines:n.original["visualPattern"]["acrossLines"]==true}}
    #[test] fn package_selection_tracks_receipt_and_preserves_dirty_draft(){
        use crate::rule_packages::Change;
        let rule=|id:&str|json!({"id":id,"name":id,"condition":condition("Words",vec!["original".into()]),"matchCase":false});
        let both=json!({"token":"A".repeat(64),"rules":[rule("old"),rule("new")]});
        let old=json!({"token":"B".repeat(64),"rules":[rule("old")]});
        let mut book=Book::default();
        book.open_catalog(both.clone()).unwrap();
        assert!(book.draft.is_none());
        assert_eq!(book.rules.len(),2);
        book.load_package(both.clone(),Change::Imported("new".into())).unwrap();
        book.load_package(both.clone(),Change::PreserveSelection).unwrap();
        assert!(book.selected_saved("new").is_ok());
        book.draft().unwrap().dirty=true;
        assert!(book.load_package(old.clone(),Change::PreserveSelection).is_err());
        assert!(book.draft().unwrap().dirty);
        book.draft().unwrap().dirty=false;
        assert!(book.load_package(both,Change::Imported("missing".into())).is_err());
        assert!(book.selected_saved("new").is_ok());
        book.load_package(old,Change::PreserveSelection).unwrap();
        assert!(book.selected_saved("old").is_ok());
    }
    #[test] fn rule_trial_uses_live_form_without_mutating_saved_rule_or_draft(){
        let rule=json!({"id":"registered","name":"原规则","condition":condition("Words",vec!["original".into()]),"matchCase":false});
        let snapshot=json!({"token":"A".repeat(64),"rules":[rule]});
        let mut book=Book::default();
        book.load_target(snapshot.clone(),Some("registered")).unwrap();
        let mut input=form(book.draft.as_ref().unwrap());
        input.words="draft-only".into();
        input.name=" 临时条件 ".into();
        let trial=book.trial_current(input.clone(),snapshot.clone()).unwrap();
        assert_eq!(trial["condition"]["words"],json!(["draft-only"]));
        assert_eq!(trial["name"],"临时条件");
        assert_eq!(book.draft.as_ref().unwrap().root.raw,"original");
        assert_eq!(book.rules[0],snapshot["rules"][0]);
        let mut changed=snapshot;
        changed["rules"][0]["name"]=json!("更新后的规则");
        assert!(book.trial_current(input,changed).is_err());
    }
    #[test] fn rule_trial_locates_the_invalid_node_and_retains_the_live_input(){
        let snapshot=json!({"token":"A".repeat(64),"rules":[]});
        let mut book=Book::default();
        book.load(snapshot.clone()).unwrap();
        book.local(Action::New("first".into(),false)).unwrap();
        let first=book.draft.as_ref().unwrap().selected;
        book.local(Action::Wrap("All".into(),form(book.draft.as_ref().unwrap()))).unwrap();
        book.local(Action::Add(form(book.draft.as_ref().unwrap()))).unwrap();
        let invalid=book.draft.as_ref().unwrap().selected;
        book.local(Action::Node(first.to_string(),form(book.draft.as_ref().unwrap()))).unwrap();
        let mut input=form(book.draft.as_ref().unwrap());
        input.words="typed but not applied".into();
        let error=book.trial_current(input,snapshot).unwrap_err();
        let focus=error.downcast_ref::<TrialInputError>().unwrap();
        assert!(focus.reveal_node);
        assert_eq!(focus.focus,RuleValidationFocus::Text);
        let draft=book.draft.as_ref().unwrap();
        assert_eq!(draft.selected,invalid);
        assert_eq!(draft.root.find(first).unwrap().raw,"typed but not applied");
        assert!(draft.dirty && book.rules.is_empty());
    }
    #[test] fn draft_and_node_identity(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::New("alpha".into(),true)).unwrap();let old=b.draft.as_ref().unwrap().selected;
        let mut f=form(b.draft.as_ref().unwrap());f.words="alpha\nbeta".into();
        b.local(Action::Wrap("All".into(),f)).unwrap();
        let d=b.draft.as_ref().unwrap();assert_eq!(d.root.find(old).unwrap().raw,"alpha\nbeta");
        b.local(Action::Add(form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words="gamma".into();b.draft().unwrap().apply(f).unwrap();
        let v=b.draft.as_ref().unwrap().value().unwrap();assert_eq!(v["condition"]["children"][0]["words"],json!(["alpha","beta"]));
        assert_eq!(v["condition"]["children"][1]["words"],json!(["gamma"]));assert!(b.clean().is_err());
    }
    #[test] fn blank_template_preserves_dirty_input_until_explicit_discard(){
        let mut book=Book::default();
        assert!(book.new_template(false).is_err());
        book.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        book.local(Action::New("未保存".into(),true)).unwrap();
        assert!(book.new_template(false).is_err());
        assert_eq!(book.draft.as_ref().unwrap().root.raw,"未保存");
        book.new_template(true).unwrap();
        let draft=book.draft.as_ref().unwrap();
        assert!(!draft.dirty && !draft.case && draft.root.raw.is_empty());
        assert_eq!(draft.name,"新规则集");
        assert!(book.rules.is_empty());
    }
    #[test] fn unsupported_rule_is_preserved(){
        let mut r=json!({"id":"old","name":"旧规则","condition":condition("Words",vec!["old".into()]),"matchCase":false});
        r["bodyTextSource"]=json!({"unknown":123});
        let mut b=Book::default();b.load(json!({"token":"B".repeat(64),"rules":[r.clone()]})).unwrap();
        assert!(!b.draft.as_ref().unwrap().editable);let f=form(b.draft.as_ref().unwrap());
        assert!(b.local(Action::Wrap("Not".into(),f)).is_err());assert_eq!(b.rules[0],r);
    }
    #[test] fn name_and_body_drafts_keep_independent_keys_and_values(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::New("Alpha body".into(),true)).unwrap();
        let body=b.draft.as_ref().unwrap().selected;
        let mut f=form(b.draft.as_ref().unwrap());f.words="alpha\n未提交文字".into();
        b.local(Action::AddName(f)).unwrap();
        let name=b.draft.as_ref().unwrap().selected;assert_ne!(body,name);
        let mut f=form(b.draft.as_ref().unwrap());f.words="alpha".into();f.name_case=true;f.full_path=true;
        b.local(Action::ChangeKind("StartsWith".into(),f)).unwrap();
        b.local(Action::Domain(false,form(b.draft.as_ref().unwrap()))).unwrap();
        let d=b.draft.as_ref().unwrap();assert_eq!(d.selected,body);assert_eq!(d.active().raw,"alpha\n未提交文字");
        let v=d.value().unwrap();assert_eq!(v["nameCondition"]["type"],"StartsWith");assert_eq!(v["nameCondition"]["text"],"alpha");
        assert_eq!(v["nameScope"],"FullPath");assert_eq!(v["nameMatchCase"],true);
    }
    #[test] fn disabling_a_saved_name_omits_it_without_losing_the_draft(){
        let mut b=Book::default();
        let mut rule=json!({"id":"r","name":"两种条件","matchCase":false,"condition":condition("Words",vec!["正文".into()]),
            "nameCondition":name_condition("Contains","原名"),"nameScope":"FullPath","nameMatchCase":true});
        b.draft=Some(Draft::open(rule.clone(),false).unwrap());
        b.local(Action::Domain(true,form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words="改名".into();
        b.local(Action::DisableName(f)).unwrap();
        let value=b.draft.as_ref().unwrap().value().unwrap();
        for key in ["nameCondition","nameScope","nameMatchCase"] {assert!(value.get(key).is_none());}
        b.local(Action::EnableBody(false,form(b.draft.as_ref().unwrap()))).unwrap();
        assert!(b.draft.as_ref().unwrap().value().is_err());
        b.local(Action::AddName(form(b.draft.as_ref().unwrap()))).unwrap();
        rule=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(rule["nameCondition"]["text"],"改名");
        assert_eq!(rule["nameScope"],"FullPath");
        assert_eq!(rule["nameMatchCase"],true);
        assert_eq!(rule["nameOnly"],true);
    }
    #[test] fn special_fields_are_validated_and_retained(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::New("one\ntwo".into(),false)).unwrap();
        b.local(Action::ChangeKind("Near".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.argument="invalid".into();f.separate=true;b.draft().unwrap().apply(f).unwrap();
        assert!(b.draft.as_ref().unwrap().value().is_err());
        let mut f=form(b.draft.as_ref().unwrap());f.argument="32".into();b.draft().unwrap().apply(f).unwrap();
        b.local(Action::Wrap("LineRange".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.argument="2".into();f.end="4".into();b.draft().unwrap().apply(f).unwrap();
        let v=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(v["condition"]["lineRange"],json!({"first":2,"last":4}));
        assert_eq!(v["condition"]["children"][0]["maximumGap"],32);assert_eq!(v["condition"]["children"][0]["separateNearTerms"],true);
    }
    #[test]
    fn body_toggle_keeps_live_text_and_never_serializes_a_hidden_body(){
        let mut b=Book::default();
        b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.new_template(false).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());
        f.words="隐藏后保留".into();f.match_case=true;
        b.local(Action::EnableBody(false,f)).unwrap();
        assert!(b.draft.as_ref().unwrap().value().is_err());
        b.local(Action::AddName(form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());
        f.words="文件名".into();
        b.draft().unwrap().apply(f).unwrap();
        let hidden=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(hidden["nameOnly"],true);
        assert_eq!(hidden["matchCase"],false);
        assert_eq!(hidden["condition"],condition("Words",vec![]));
        b.local(Action::EnableBody(true,form(b.draft.as_ref().unwrap()))).unwrap();
        let active=b.draft.as_ref().unwrap().value().unwrap();
        assert!(active.get("nameOnly").is_none());
        assert_eq!(active["condition"]["words"],json!(["隐藏后保留"]));
        assert_eq!(active["matchCase"],true);
    }
    #[test]
    fn conflict_copy_reads_live_form_without_replacing_original(){
        let value=json!({"id":"a","name":"原规则","condition":condition("Words",vec!["原文".into()]),"matchCase":false});
        let mut b=Book::default();
        b.load(json!({"token":"A".repeat(64),"rules":[value]})).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());
        f.name=" 保留本次输入 ".into();
        f.words="未保存正文".into();
        assert!(b.conflict_candidate("a",&f).is_err());
        b.conflict=true;
        assert!(b.conflict_candidate("b",&f).is_err());
        let candidate=b.conflict_candidate("a",&f).unwrap();
        assert_eq!(candidate["name"],"保留本次输入");
        assert_eq!(candidate["condition"]["words"],json!(["未保存正文"]));
        assert_eq!(b.draft.as_ref().unwrap().original,value);
        assert_eq!(b.rules,vec![value]);
        f.key="stale".into();
        assert!(b.conflict_candidate("a",&f).is_err());
    }
    #[test]
    fn legacy_physical_rows_preserve_source_and_reject_scope_conflicts(){
        let mut rows=condition("LegacyMatchedRows",vec![]);
        rows["legacyRows"]=json!({"version":1,"lines":[2,9]});
        rows["children"]=json!([condition("Words",vec!["甲".into()]),condition("Words",vec!["乙".into()])]);
        let original=json!({"id":"a","name":"按行","condition":rows,"matchCase":false});
        let mut draft=Draft::open(original.clone(),false).unwrap();
        assert!(draft.editable);
        let mut f=form(&draft);
        f.scope.file_name=true;
        f.scope.folder=true;
        draft.apply(f).unwrap();
        let metadata=draft.value().unwrap();
        assert_eq!(metadata["condition"]["includeFolderPath"],true);
        let mut f=form(&draft);
        f.scope.limit_lines=true;
        f.scope.first="4".into();
        draft.apply(f).unwrap();
        assert!(draft.value().unwrap_err().to_string().contains("请先取消"));
        let mut f=form(&draft);
        f.scope.file_name=false;f.scope.folder=false;f.scope.per_line=true;
        draft.apply(f).unwrap();
        let value=draft.value().unwrap();
        assert_eq!(value["condition"]["bodyLineByLine"],true);
        assert_eq!(value["condition"]["bodyLines"]["first"],4);
        assert_eq!(without_scope(&value["condition"]),rows);
        assert_eq!(draft.value_with_name("按行",Some(&mut None)).unwrap(),value);
        let mut broken=original;
        broken["condition"]["legacyRows"]["lines"]=json!([2,2]);
        assert!(!editable(&broken));
    }
    #[test]
    fn root_scope_rules_keep_metadata_separate_from_line_bounds(){
        let body=condition("Words",vec!["资料".into()]);
        let mut scope=crate::scan_conditions::BodyScope{file_name:true,folder:true,..Default::default()};
        let scoped=with_scope(&body,&scope).unwrap();
        assert_eq!(scoped["includeFileName"],true);
        let original=json!({"id":"a","name":"范围","matchCase":false,"condition":scoped});
        let mut draft=Draft::open(original.clone(),false).unwrap();
        assert!(draft.editable);
        assert_eq!(draft.value().unwrap(),original);
        scope.limit_lines=true;scope.first="3".into();scope.last="5".into();scope.per_line=true;
        let mut f=form(&draft);f.scope=scope.clone();draft.apply(f).unwrap();
        let result=draft.value().unwrap();
        assert_eq!(result["condition"]["bodyLines"],json!({"first":3,"last":5}));
        assert_eq!(result["condition"]["bodyLineByLine"],true);
        assert!(result["condition"].get("includeFileName").is_none());
        scope.last="1".into();assert!(with_scope(&body,&scope).is_err());
        scope.limit_lines=false;scope.per_line=false;
        for kind in ["Near","VisualPattern","LineRange","FileHash"]{
            let value=with_scope(&condition(kind,vec![]),&scope).unwrap();
            assert!(value.get("includeFolderPath").is_none());
        }
    }
    #[test]
    fn edited_source_detaches_only_changed_domain(){
        let source=json!({"base64":"YQ==","sha256":rule_source::sha256(b"a").unwrap(),"encoding":"Utf8",
            "wildcards":true,"requireAll":false,"normalizeQuotes":false});
        let rule=json!({"id":"source","name":"原规则","condition":condition("Words",vec!["a".into()]),"matchCase":false,
            "nameCondition":name_condition("Contains","a"),"bodyTextSource":source,"nameTextSource":source});
        let mut draft=Draft::open(rule.clone(),false).unwrap();
        assert!(draft.editable);
        let mut f=form(&draft);f.name="改名".into();f.match_case=true;
        draft.apply(f).unwrap();
        let renamed=draft.value().unwrap();
        assert_eq!(renamed["bodyTextSource"],source);
        assert_eq!(renamed["nameTextSource"],source);
        let mut f=form(&draft);f.words="新词".into();
        draft.apply(f).unwrap();
        let edited=draft.value().unwrap();
        assert!(edited.get("bodyTextSource").is_none());
        assert_eq!(edited["nameTextSource"],source);
        assert_eq!(draft.original,rule);
        let mut scoped=rule.clone();scoped["condition"]["includeFolderPath"]=json!(true);
        detach_changed_sources(&rule,&mut scoped);
        assert_eq!(scoped["bodyTextSource"],source);
    }
    #[test] fn name_only_does_not_enable_or_drop_body(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewName).unwrap();let mut f=form(b.draft.as_ref().unwrap());f.words=".txt".into();
        b.local(Action::ChangeKind("EndsWith".into(),f)).unwrap();
        assert!(b.local(Action::Domain(false,form(b.draft.as_ref().unwrap()))).is_err());
        let v=b.draft.as_ref().unwrap().value().unwrap();assert_eq!(v["nameOnly"],true);assert_eq!(v["condition"]["words"],json!([]));
        assert_eq!(v["nameCondition"]["text"],".txt");
    }
    #[test] fn name_word_source_stays_in_domain_and_restores_literal() {
        let mut b=Book::default();
        b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewName).unwrap();
        let draft=b.draft.as_ref().unwrap();
        let id=draft.original["id"].as_str().unwrap().to_owned();
        let key=draft.selected.to_string();
        let mut f=form(draft);
        f.words="采购".into();
        let reference=json!({"path":r"D:\fixtures\名称.txt","encoding":"Utf8","matchWholeName":false,"previewSha256":"B".repeat(64)});
        let input=json!({"type":"WordList","wordList":reference});
        assert!(b.local(Action::SetWordSource(id.clone(),key.clone(),false,input.clone(),f.clone())).is_err());
        b.local(Action::SetWordSource(id,key,true,input,f)).unwrap();
        let draft=b.draft.as_mut().unwrap();
        let saved=draft.value().unwrap();
        assert!(editable(&saved));
        assert!(draft.change_relation("RequireAll").is_err());
        assert!(saved["nameCondition"].get("requireAll").is_none());
        assert_eq!(saved["nameCondition"]["wordList"],reference);
        assert_eq!(Draft::open(saved.clone(),false).unwrap().value().unwrap(),saved);
        draft.structural(5).unwrap();
        assert_eq!(draft.active().raw,"采购");
        draft.structural(6).unwrap();
        let next=form(draft);
        b.local(Action::ChangeKind("Contains".into(),next)).unwrap();
        let draft=b.draft.as_mut().unwrap();
        assert!(draft.active().original["wordList"].is_null());
        draft.structural(5).unwrap();
        assert_eq!(draft.value().unwrap(),saved);
    }
    #[test] fn word_source_rejects_stale_keys_and_roundtrips_inside_group(){
        let mut b=Book::default();
        b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::New("原词".into(),true)).unwrap();
        let draft=b.draft.as_ref().unwrap();
        let id=draft.original["id"].as_str().unwrap().to_owned();
        let key=draft.selected.to_string();
        let mut f=form(draft);
        f.require_all=true;
        f.whole_words=true;
        let reference=json!({"path":r"D:\fixtures\中文.txt","encoding":"Automatic","matchWholeName":true,"previewSha256":"A".repeat(64)});
        let input=json!({"type":"WordList","wordList":reference});
        for (rule,node) in [("stale",key.as_str()),(id.as_str(),"stale")] {
            assert!(b.local(Action::SetWordSource(rule.into(),node.into(),false,input.clone(),f.clone())).is_err());
        }
        assert_eq!(b.draft.as_ref().unwrap().root.raw,"原词");
        b.local(Action::SetWordSource(id,key,false,input,f)).unwrap();
        let draft=b.draft.as_mut().unwrap();
        draft.structural(5).unwrap();
        assert_eq!(draft.root.raw,"原词");
        draft.structural(6).unwrap();
        let next=form(draft);
        b.local(Action::Wrap("Any".into(),next)).unwrap();
        let saved=b.draft.as_ref().unwrap().value().unwrap();
        let child=&saved["condition"]["children"][0];
        assert_eq!(child["wordList"],reference);
        assert_eq!(child["wholeWords"],true);
        assert_eq!(child["requireAll"],true);
        assert!(editable(&saved));
        assert_eq!(Draft::open(saved.clone(),false).unwrap().value().unwrap(),saved);
        let mut unknown=saved;
        unknown["condition"]["children"][0]["wordList"]["unknown"]=json!(true);
        assert!(!editable(&unknown));
    }
    #[test] fn hash_rule_sources_roundtrip_and_reject_stale_callback(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewHash).unwrap();
        let id=b.draft.as_ref().unwrap().original["id"].as_str().unwrap().to_owned();
        let path=r"D:\fixtures\example.bin";
        for kind in ["SampleFile","ListFile","Values"]{
            let mut hash=json!({"algorithms":["Sha256"],"source":kind,"values":["A".repeat(64)]});
            if kind!="Values"{
                hash["reference"]=json!({"path":path,"encoding":"Automatic","matchWholeName":true});
                hash["snapshot"]=json!({"path":path,"entries":1,"sha256":"B".repeat(64)});
            }
            let input=json!({"type":"FileHash","fileHash":hash});
            let f=form(b.draft.as_ref().unwrap());
            assert!(b.local(Action::SetHashSource("stale".into(),input.clone(),f)).is_err());
            b.local(Action::SetHashSource(id.clone(),input,form(b.draft.as_ref().unwrap()))).unwrap();
            let saved=b.draft.as_ref().unwrap().value().unwrap();
            let h=&saved["condition"]["fileHash"];
            assert_eq!(h["source"],kind);assert!(h["snapshot"].is_null());
            if kind!="Values"{assert_eq!(h["values"],json!([]));assert_eq!(h["reference"]["path"],path);}
            else{assert!(h["reference"].is_null());assert_eq!(h["values"][0],"A".repeat(64));}
            assert!(editable(&saved));
            assert_eq!(Draft::open(saved.clone(),false).unwrap().value().unwrap(),saved);
        }
    }
    #[test] fn direct_hash_values_are_root_only_and_source_safe(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewHash).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words="invalid".into();
        b.draft().unwrap().apply(f).unwrap();assert!(b.draft.as_ref().unwrap().value().is_err());
        let mut f=form(b.draft.as_ref().unwrap());f.hashes=[true,true,true,true];f.words=[32,40,64,128].map(|n|"a".repeat(n)).join("\n");
        b.draft().unwrap().apply(f).unwrap();
        let v=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(v["condition"]["fileHash"]["algorithms"],json!(["Md5","Sha1","Sha256","Sha512"]));
        assert_eq!(v["condition"]["fileHash"]["values"][2],"A".repeat(64));assert!(v["condition"]["words"].as_array().unwrap().is_empty());
        assert!(b.local(Action::Wrap("Not".into(),form(b.draft.as_ref().unwrap()))).is_err());
        let mut r=v.clone();r["condition"]["fileHash"]["source"]=json!("SampleFile");r["condition"]["fileHash"]["reference"]=json!({"path":"untouched"});
        assert!(!editable(&r));assert!(Draft::open(r,false).is_ok());
        let mut f=form(b.draft.as_ref().unwrap());f.hashes=[true,false,false,false];
        b.draft().unwrap().apply(f).unwrap();assert!(b.draft.as_ref().unwrap().value().is_err());
    }
    #[test] fn removing_final_name_part_leaves_one_empty_editor(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewName).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words="甲".into();
        b.local(Action::ChangeKind("Pattern".into(),f)).unwrap();
        b.local(Action::PatternPart("remove".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let d=b.draft.as_ref().unwrap();
        assert_eq!(d.active().original["parts"],json!([{"type":"Text","text":""}]));
        assert!(d.active().raw.is_empty() && d.value().is_err());
        let mut node=d.active().clone();
        node.original["parts"]=Value::Array(vec![json!({"type":"AnyText","text":""});64]);
        let mut group=d.active().clone();
        group.original["parts"]=json!([]);
        group.children=vec![node;6];
        assert_eq!(group.name_part_count(),384);
        group.children.push(d.active().clone());
        assert_eq!(group.name_part_count(),385);
    }
    #[test] fn name_parts_edit_reorder_and_preserve_anchor_and_legacy(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::NewName).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words="alpha".into();
        b.local(Action::ChangeKind("StartsWith".into(),f)).unwrap();
        b.local(Action::ChangeKind("Pattern".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        b.local(Action::PatternPart("AnyText".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        b.local(Action::PatternPart("Text".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.words=".docx".into();f.pattern_end=true;
        b.local(Action::PatternPart("up".into(),f)).unwrap();
        b.local(Action::PatternPart("down".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let v=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(v["nameCondition"]["parts"],json!([{"type":"Text","text":"alpha"},{"type":"AnyText","text":""},{"type":"Text","text":".docx"}]));
        assert_eq!(v["nameCondition"]["fromStart"],true);assert_eq!(v["nameCondition"]["toEnd"],true);
        assert!(b.local(Action::ChangeKind("Contains".into(),form(b.draft.as_ref().unwrap()))).is_err());
        let mut legacy=v.clone();legacy["nameCondition"]["parts"][1]["type"]=json!("LegacyCharacter");
        assert!(!editable(&legacy));assert!(Draft::open(legacy,false).is_ok());
        b.local(Action::PatternPart("OneCharacter".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        b.local(Action::PatternPart("remove".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        assert_eq!(b.draft.as_ref().unwrap().value().unwrap(),v);
    }
    #[test] fn visual_pattern_limits_and_selection(){
        let mut b=Book::default();b.load(json!({"token":"A".repeat(64),"rules":[]})).unwrap();
        b.local(Action::New("ID-".into(),false)).unwrap();
        b.local(Action::ChangeKind("VisualPattern".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        b.local(Action::PatternPart("Digit".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        let mut f=form(b.draft.as_ref().unwrap());f.argument="4".into();f.end="3".into();
        assert!(b.draft().unwrap().apply(f).is_err());
        let mut f=form(b.draft.as_ref().unwrap());f.argument="3".into();f.end="3".into();
        b.local(Action::PatternPart("0".into(),f)).unwrap();
        let v=b.draft.as_ref().unwrap().value().unwrap();
        assert_eq!(v["condition"]["visualPattern"],json!({"acrossLines":false,"parts":[visual_part("Literal","ID-"),{"kind":"Digit","text":"","minimum":3,"maximum":3}]}));
        assert!(b.local(Action::ChangeKind("Words".into(),form(b.draft.as_ref().unwrap()))).is_err());
        b.local(Action::PatternPart("LineBreak".into(),form(b.draft.as_ref().unwrap()))).unwrap();
        assert!(b.draft.as_ref().unwrap().value().is_err());
        let mut f=form(b.draft.as_ref().unwrap());f.across_lines=true;b.draft().unwrap().apply(f).unwrap();
        assert!(b.draft.as_ref().unwrap().value().is_ok());
        let mut invalid=v["condition"]["visualPattern"].clone();invalid["parts"][0]["minimum"]=json!(0);invalid["parts"][1]["minimum"]=json!(0);
        assert!(validate_visual(&invalid).is_err());
        invalid["parts"][0]["text"]=json!("x".repeat(256));invalid["parts"][0]["maximum"]=json!(64);invalid["parts"][1]["minimum"]=json!(1);
        assert!(validate_visual(&invalid).is_err());
        let mut legacy=v;legacy["condition"]["visualPattern"]["referenceCase"]=json!(true);assert!(!editable(&legacy));
    }
    #[test] fn saved_source_is_unchanged_and_not_resent_for_execution(){
        let mut r=json!({"id":"source","name":"Imported","condition":condition("Words",vec!["old".into()]),"matchCase":false,"bodyTextSource":{"base64":"b2xk","sha256":"A".repeat(64),"encoding":"Utf8"}});
        let original=r.clone();let mut b=Book::default();
        b.load(json!({"token":"A".repeat(64),"rules":[r.clone()]})).unwrap();
        assert!(!b.draft.as_ref().unwrap().editable);r.as_object_mut().unwrap().remove("bodyTextSource");
        assert_eq!(b.saved().unwrap(),r);assert_eq!(b.rules[0],original);
    }
    #[test] fn source_replacement_preserves_other_domain_and_options(){
        let rule=json!({"id":"both","name":"Both","condition":condition("Words",vec!["old".into()]),"matchCase":true,
            "nameCondition":name_condition("Contains","file"),"nameScope":"FullPath","nameMatchCase":true,
            "nameTextSource":{"base64":"old-name"},"bodyTextSource":{"base64":"old-body"}});
        let preview=json!({"kind":"Content","entries":1,"issues":[],"bodyCondition":condition("Words",vec!["new".into()]),"source":{"base64":"new-body"}});
        let result=replace_source(&rule,&preview,"Content").unwrap();
        let mut expected=rule.clone();expected["condition"]=preview["bodyCondition"].clone();expected["bodyTextSource"]=preview["source"].clone();assert_eq!(result,expected);
        let mut scoped=rule.clone();
        scoped["condition"]["includeFileName"]=json!(true);
        scoped["condition"]["includeFolderPath"]=json!(true);
        scoped["condition"]["bodyLines"]=json!({"first":2,"last":4});
        scoped["condition"]["bodyLineByLine"]=json!(true);
        let updated=replace_source(&scoped,&preview,"Content").unwrap();
        for field in ["includeFileName","includeFolderPath","bodyLines","bodyLineByLine"] {
            assert_eq!(updated["condition"][field],scoped["condition"][field]);
        }
        let mut near=preview.clone();near["bodyCondition"]["type"]=json!("Near");
        assert!(replace_source(&scoped,&near,"Content").unwrap_err().to_string().contains("文件名和所在位置"));
        assert!(replace_source(&rule,&preview,"Name").is_err());
    }
}

#[cfg(test)]
#[test]
fn batch_write_rejects_hidden_duplicate_stale_and_conflicting_rules() -> Result<()> {
    let root = std::path::PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").unwrap())
        .join(format!("batch-visible-{}-{}", std::process::id(), std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)?.as_nanos()));
    std::fs::create_dir(&root)?;
    let token = "A".repeat(64);
    let rules = vec![json!({"id":"a","name":"采购","condition":{}}), json!({"id":"b","name":"其他","condition":{}})];
    let latest = json!({"token":token, "rules":rules});
    let mut book = Book::default();
    book.token = Some(token.clone());
    book.rules = rules;
    book.list_filter.refresh(&root);
    book.list_filter.set("采购", None);
    let one = ["a".to_string()];
    assert!(book.batch_enabled(&root,&token,&["b".into()],false,latest.clone()).is_err());
    assert!(book.batch_enabled(&root,&token,&["a".into(),"a".into()],false,latest.clone()).is_err());
    assert!(book.batch_enabled(&root,&"B".repeat(64),&one,false,latest.clone()).is_err());
    assert!(super::rule_organization::load(&root)?.is_empty());
    book.batch_enabled(&root,&token,&one,false,latest.clone())?;
    let mut other = super::rule_organization::ListFilter::default();
    other.refresh(&root);
    other.batch(&root,&one,true)?;
    assert!(book.batch_enabled(&root,&token,&one,false,latest).is_err());
    assert!(super::rule_organization::load(&root)?.is_empty());
    for name in ["rule-organization.lock","rule-package-journal.json.lock","rule-organization.json"] {
        if root.join(name).is_file() { std::fs::remove_file(root.join(name))?; }
    }
    std::fs::remove_dir(root)?;
    Ok(())
}
