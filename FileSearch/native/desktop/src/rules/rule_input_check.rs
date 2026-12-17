//! Read-only inspection of the active editor, including collapsed branches.
//! Never opens a reference or starts a trial.
use super::{Domain, Node, Result, require, temporary_sources};
use std::collections::{HashMap, HashSet};

#[derive(Default, Clone)]
pub(super) struct Check {
    pub first: Option<u64>,
    pub errors: HashMap<u64,String>,
    pub parents: HashSet<u64>,
    counts: [usize; 2],
    scalars: [usize; 2],
}

impl Check {
    pub fn run(root:&Node) -> Self {
        let mut state = Self::default();
        state.visit(root,1,false,false);
        if state.errors.is_empty() && (state.counts[0]>64 || state.scalars[0]>4096 ||
            state.counts[1]>512 || state.scalars[1]>32768) {
            state.error(root.key,"近似文字条件总量超过限制，请减少条件。".into());
        }
        state
    }

    fn error(&mut self,key:u64,message:String) {
        self.first.get_or_insert(key);
        self.errors.insert(key,message);
    }

    fn visit(&mut self,n:&Node,depth:usize,duplicate:bool,frozen:bool) {
        if !frozen { if let Err(error)=own(n,depth) { self.error(n.key,error.to_string()); } }
        if n.kind()=="FuzzyText" && !duplicate {
            let slot=usize::from(!n.original["fuzzyText"]["legacyLikeProfile"].is_null());
            self.counts[slot]+=1;
            self.scalars[slot]+=n.raw.chars().count();
        }
        let before=self.errors.len();
        let mut seen=HashSet::new();
        for child in &n.children {
            let duplicate=n.kind()=="LegacyMatchedRows" && child.kind()=="FuzzyText"
                && !child.original["fuzzyText"]["legacyLikeProfile"].is_null()
                && !seen.insert((child.raw.as_str(),child.choice.as_str(),
                    child.original["fuzzyText"]["legacyLikeProfile"].as_i64(),child.original["wholeWords"]==true));
            self.visit(child,depth+1,duplicate,frozen || n.kind()=="LegacyMatchedRows");
        }
        if self.errors.len()!=before { self.parents.insert(n.key); }
    }

    pub fn issue(&self,key:u64)->Option<(&'static str,&str)> {
        if let Some(message)=self.errors.get(&key) { return Some(("输入有误",message)); }
        self.parents.contains(&key).then_some(("子项有误","此组包含待修正条件，请展开逻辑结构或查看条件总览。"))
    }
}

fn legacy_pattern(pattern:&str)->bool {
    (3..=256).contains(&pattern.encode_utf16().count()) &&
        !pattern.starts_with('*') && !pattern.ends_with('*') &&
        (1..=8).contains(&pattern.matches('*').count()) && !pattern.contains("**") &&
        !pattern.chars().any(|ch|ch.is_control() || ch.is_whitespace() || matches!(ch,'?'|'<'|'>')) &&
        (!pattern.contains('"') || (pattern.matches('"').count()==2 &&
            pattern.find("\"*\"").is_some_and(|i|i>0 && i+3<pattern.len())))
}

pub(super) fn legacy_rows(n:&Node,depth:usize)->bool {
    let v=&n.original;
    let Some(lines)=v["legacyRows"]["lines"].as_array() else { return false; };
    if depth!=1 || v["legacyRows"]["version"]!=1 || !(1..=512).contains(&lines.len()) ||
       n.children.len()!=lines.len() || !n.raw.is_empty() || v["wholeWords"]==true ||
       v["separateNearTerms"]==true || ["wordList","wordListSource","fileHash","fuzzyText","maximumGap",
            "legacyLineLength","lineRange","visualPattern"].iter().any(|k|!v[*k].is_null()) {return false;}
    let mut previous=0;
    for line in lines {
        let Some(value)=line.as_i64() else { return false; };
        if value<=previous || value>i32::MAX as i64 {return false;}
        previous=value;
    }
    let mut pending:Vec<_>=n.children.iter().map(|child|(child,2)).collect();
    let mut nodes=1;
    while let Some((child,level))=pending.pop() {
        nodes+=1;
        let item=&child.original;
        if level>64 || nodes+pending.len()+child.children.len()>2048 ||
            !matches!(child.kind(),"Words"|"All"|"Any"|"Not"|"FuzzyText"|"LegacyWordPattern"|"Near"|"LineRange"|"VisualPattern") ||
            item["words"].as_array().is_none_or(|words|words.len()>4096) ||
            ["wordList","wordListSource","fileHash","legacyRows","bodyLines"].iter().any(|k|!item[*k].is_null()) ||
            item["includeFileName"]==true || item["includeFolderPath"]==true || item["bodyLineByLine"]==true {return false;}
        pending.extend(child.children.iter().map(|row|(row,level+1)));
    }
    true
}

fn own(n:&Node,depth:usize)->Result<()> {
    let v=&n.original;
    let count=n.children.len();
    if n.domain==Domain::Body {
        require(depth<=n.domain.edit_levels() || n.kind()=="LegacyMatchedRows","条件层数已超过编辑器限制。")?;
        let path=v["includeFileName"]==true || v["includeFolderPath"]==true;
        let lines=!v["bodyLines"].is_null() || v["bodyLineByLine"]==true;
        require(depth==1 || !(path || lines),"文件名、所在位置和整组正文范围须在根条件设置。")?;
        require(!lines || !(path || n.kind()=="FileHash"),"请检查整组正文行范围与查找位置。")?;
        if lines { crate::scan_conditions::BodyScope::read(v)?; }
    }
    match n.kind() {
        "All"|"Any"|"Not"|"LineRange"=>{
            require(count>0 && (!matches!(n.kind(),"Not"|"LineRange") || count==1)
                && (n.domain!=Domain::Name || count<=64),"请检查条件组的子条件数量。")?;
            if n.kind()=="LineRange" {
                let first=n.argument.parse::<i32>().unwrap_or(0);
                require(first>0 && (n.end.trim().is_empty() || n.end.parse::<i32>().is_ok_and(|last|last>=first)),
                    "请填写有效的分支行范围。")?;
            }
        }
        "LegacyMatchedRows"=>require(legacy_rows(n,depth),"请检查词表物理行条件。")?,
        _ if count!=0=>return Err("请检查条件组的子条件数量。".into()),
        "WordList"=> {
            require(!v["wordList"].is_null(),"请选择本机词表文件。")?;
            temporary_sources::Source::read(v)?;
        }
        "FileHash" if depth!=1=>return Err("文件校验只能作为单独的根条件。".into()),
        "FuzzyText" if !v["fuzzyText"]["legacyLikeProfile"].is_null()=>{
            require(!n.raw.trim().is_empty() && !n.raw.contains(['\r','\n','\0']) && n.raw.encode_utf16().count()<=4096
                && v["fuzzyText"]["legacyLikeProfile"].as_u64().is_some_and(|p|p<=2),"请检查词表近似文字。")?;
        }
        "Words"|"Near"|"FileHash"|"FuzzyText"|"VisualPattern"|"Contains"|"StartsWith"|"EndsWith"|"Equals"|"Pattern"|"NoExtension"=>{
            n.serialize(depth,&mut 0)?;
        }
        "LegacyWordPattern"=>require(legacy_pattern(&n.raw),"请保留一个两侧有文字的词内变化条件。")?,
        _=>return Err("请选择有效的匹配方式。".into()),
    }
    Ok(())
}

pub(super) fn source(n:&Node,root:bool)->(&'static str,String) {
    let v=&n.original;
    match n.kind() {
        "WordList"=>{
            let snapshot=&v["wordListSource"];
            if v["wordList"].is_null() { return ("未选词表","请选择本机词表文件。".into()); }
            if snapshot.is_null() { return ("待读取","已记录词表路径；当前未核对内容。开始扫描时读取。".into()); }
            if snapshot["changedSincePreview"]==true { return ("来源有变化","来源与之前预览的内容不同，请检查。".into()); }
            ("已预览",format!("上次读取记录：{} 条 · {}。不代表当前文件未变化或规则已匹配。",
                crate::result_scope::formatted_count(snapshot["entries"].as_u64().unwrap_or_default()),snapshot["encoding"].as_str().unwrap_or("")))
        }
        "FileHash" if !root=>("位置受限","现有嵌套文件校验按原值保留，不允许新建或移入组内。".into()),
        "FileHash" if v["fileHash"]["source"]!="Values"=>{
            let hash=&v["fileHash"];
            if hash["reference"].is_null() { return ("未选文件","请选择用于校验的本机文件。".into()); }
            if hash["snapshot"].is_null() { return ("待读取","已记录来源；当前未核对内容。开始扫描时读取。".into()); }
            ("已读取",format!("上次读取记录：{} 项校验值。不代表当前文件未变化或匹配成功。",
                crate::result_scope::formatted_count(hash["snapshot"]["entries"].as_u64().unwrap_or_default())))
        }
        "LegacyMatchedRows"=>("来源受保护","请通过词表原文编辑器修改物理行条件。".into()),
        "LegacyWordPattern"=>("来源受保护","此条件保留词表专用的词内变化方式。".into()),
        _ if !v["fuzzyText"]["legacyLikeProfile"].is_null()=>("来源受保护","此条件保留原词表的相似匹配方式。".into()),
        _ if v["visualPattern"]["referenceCase"]==true=>("来源受保护","此条件保留原词表的样式匹配方式。".into()),
        "Pattern" if v["parts"].as_array().is_some_and(|parts|parts.iter().any(|p|
            !matches!(p["type"].as_str(),Some("Text"|"AnyText"|"OneCharacter"))))=>
                ("来源受保护","此条件保留原词表的名称样式片段。".into()),
        _ if !v["wordList"].is_null()=>("来源受保护","此条件仍保留词表来源。".into()),
        _=>("待校验","尚未执行完整规则校验或试查。".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{make_node,outline};
    use serde_json::json;

    #[test]
    fn local_errors_keep_first_and_ancestors() {
        let mut root=make_node(1,"All",Domain::Name);
        let mut group=make_node(2,"Any",Domain::Name);
        group.children.push(make_node(3,"Contains",Domain::Name));
        root.children.push(group);
        root.children.push(make_node(4,"StartsWith",Domain::Name));
        let check=Check::run(&root);
        assert_eq!(check.first,Some(3));
        assert_eq!(check.errors.len(),2);
        assert_eq!(check.issue(1).unwrap().0,"子项有误");
        assert_eq!(check.issue(2).unwrap().0,"子项有误");
        assert_eq!(check.issue(4).unwrap().0,"输入有误");
    }

    #[test]
    fn ordinary_budget_counts_scalars_not_utf16_units() {
        let mut root=make_node(1,"All",Domain::Body);
        for k in 2..=65 {
            let mut child=make_node(k,"FuzzyText",Domain::Body);
            child.raw="😀".repeat(64);
            root.children.push(child);
        }
        assert!(Check::run(&root).errors.is_empty());
        root.children[0].raw.push('字');
        assert_eq!(Check::run(&root).first,Some(1));
    }

    #[test]
    fn frozen_rows_share_only_identical_direct_like_budget() {
        let mut root=make_node(1,"LegacyMatchedRows",Domain::Body);
        root.original["legacyRows"]=json!({"version":1,"lines":[1,3,6]});
        for k in 2..=4 {
            let mut child=make_node(k,"FuzzyText",Domain::Body);
            child.raw="甲乙".into();
            child.original["fuzzyText"]=json!({"text":"甲乙","level":"Similar","legacyLikeProfile":1});
            child.original["wholeWords"]=json!(k==4);
            root.children.push(child);
        }
        let check=Check::run(&root);
        assert!(check.errors.is_empty());
        assert_eq!(check.counts,[0,2]);
        assert_eq!(outline::entries(&root).len(),1);
        root.original["legacyRows"]["lines"]=json!([1,1,6]);
        assert_eq!(Check::run(&root).first,Some(1));
    }

    #[test]
    fn legacy_pattern_respects_quotes_control_and_utf16_limit() {
        assert!(legacy_pattern("甲\"*\"乙"));
        for bad in ["*甲乙","甲**乙","甲*乙?","甲\t*乙","\"*\"乙"] {assert!(!legacy_pattern(bad));}
        assert!(!legacy_pattern(&format!("{}*乙","😀".repeat(128))));
    }
}
