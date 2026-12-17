//! 从本次待写入对象生成只读预览。物理行说明只来自合并前的正式转换器。
use super::*;
use crate::{ImportMeaning, ImportPreviewNode as Item};
use slint::SharedString;

pub(super) fn collect_meanings(row:&ImportRow, reply:&Value, out:&mut Vec<ImportMeaning>) {
    let Some(entries)=reply["lineMeanings"].as_array() else{return};
    if Some(entries.len() as u64)!=reply["entries"].as_u64(){return;}
    let start=out.len();
    let mut last=0;
    for entry in entries {
        let line=entry["line"].as_i64().and_then(|n|i32::try_from(n).ok()).unwrap_or(0);
        let label=entry["text"].as_str().unwrap_or("");
        if line<=last || label.is_empty(){out.truncate(start);return;}
        out.push(ImportMeaning{file:row.id,line,label:label.into()});
        last=line;
    }
}

pub(super) fn line_summary(w:&RuleTextImportWindow,file:i32,line:i32)->SharedString {
    if w.get_version()!=w.get_checked_version(){return Default::default();}
    let rows=w.get_meanings();
    let (mut lo,mut hi)=(0,rows.row_count());
    while lo<hi {
        let mid=(lo+hi)/2;
        let Some(item)=rows.row_data(mid) else{break};
        match (item.file,item.line).cmp(&(file,line)) {
            std::cmp::Ordering::Equal=>return item.label,
            std::cmp::Ordering::Less=>lo=mid+1,
            std::cmp::Ordering::Greater=>hi=mid,
        }
    }
    Default::default()
}

pub(super) fn impact(target:i32,prior:Option<&Value>,items:&[Checked])->String {
    if target<2{return String::new();}
    let Some(saved)=prior else{return String::new()};
    let mut parts=vec![];
    for (kind,label) in [("Name","名称条件"),("Content","正文条件")] {
        let supplied=items.iter().any(|item|item.kind()==kind);
        let verb=match (supplied,has_field(saved,kind)) {
            (true,true) if target==2=>"替换",(true,true)=>"追加",
            (true,false)=>"新增",(false,true)=>"保留",(false,false)=>continue,
        };
        parts.push(format!("{verb}{label}"));
    }
    format!("「{}」将{}",saved["name"].as_str().unwrap_or(""),parts.join("，"))
}

fn push(rows:&mut Vec<Item>,depth:i32,caption:String,branch:bool) {
    rows.push(Item{depth,caption:caption.into(),branch,expanded:depth<3,
        index:rows.len() as i32,..Default::default()});
}

fn condition_rows(n:&Node,depth:i32,rows:&mut Vec<Item>)->usize {
    let all=n.original["requireAll"]==true;
    let text=&n.raw;
    let whole=if n.original["wholeWords"]==true{"完整词语 · "}else{""};
    let subject=match n.kind() {
        "All"=>format!("同时满足以下 {} 项",n.children.len()),
        "Any"=>format!("满足以下任一项（{} 项）",n.children.len()),
        "Not"=>"排除以下条件".into(),
        "LegacyMatchedRows"=>format!("按词表行计数 · {}行满足",if all{"全部"}else{"任一"}),
        "Words"=>format!("{whole}{}   {}",if !text.contains('\n'){"包含"}else if all{"包含全部"}else{"包含任一"},
            text.split('\n').map(|s|format!("「{s}」")).collect::<Vec<_>>().join("、")),
        "Near"=>format!("最多相隔 {} 个字符{}   {}",n.argument,if n.separate{"，不重叠"}else{""},text.replace('\n'," 与 ")),
        "FuzzyText"=>format!("近似文字   {text} · {}",match n.choice.as_str(){"VerySimilar"=>"非常相似","Approximate"=>"近似",_=>"相似"}),
        "LineRange"=>format!("限定正文行   第 {} 行至 {}",n.argument,if n.end.is_empty(){"末尾"}else{&n.end}),
        "LegacyWordPattern"=>format!("词内可变文字   {text}"),
        "Contains"=>format!("{whole}包含「{text}」"),
        "StartsWith"=>format!("以「{text}」开头"),
        "EndsWith"=>format!("以「{text}」结尾"),
        "Equals"=>format!("完全等于「{text}」"),
        "NoExtension"=>"没有扩展名".into(),
        "Pattern"=>{
            let parts=n.original["parts"].as_array().into_iter().flatten().map(|p|{
                if p["type"]=="Text"{format!("「{}」",p["text"].as_str().unwrap_or(""))}
                else{name_part_label(p["type"].as_str().unwrap_or("")).to_owned()}
            }).collect::<Vec<_>>();
            format!("名称样式   {}{}{}",if n.original["fromStart"]==true{"从开头 · "}else{""},
                parts.join(" · "),if n.original["toEnd"]==true{" · 到结尾"}else{""})
        },
        "VisualPattern"=>{
            let shape=&n.original["visualPattern"];
            let parts=shape["parts"].as_array().into_iter().flatten().map(|p|{
                let label=if p["kind"]=="Literal"{format!("「{}」",p["text"].as_str().unwrap_or(""))}
                    else{visual_label(p["kind"].as_str().unwrap_or("")).to_owned()};
                format!("{label}（{}–{} 次）",p["minimum"],p["maximum"])
            }).collect::<Vec<_>>();
            format!("文字样式{}   {}",if shape["acrossLines"]==true{"（可跨行）"}else{""},parts.join(" · "))
        },
        "WordList"=>format!("{}   {}",if all{"词表全部词"}else{"词表任一词"},n.original["wordList"]["path"].as_str().unwrap_or("")),
        "FileHash"=>format!("文件校验   {text}"),
        _=>"保留原有专用条件".into(),
    };
    push(rows,depth,subject,!n.children.is_empty());
    if n.children.is_empty(){1}else{n.children.iter().map(|child|condition_rows(child,depth+1,rows)).sum()}
}

pub(super) fn project(draft:&Draft,rows:&mut Vec<Item>) {
    let start=rows.len();
    push(rows,0,String::new(),true);
    let mut count=0;
    let case=|sensitive|if sensitive{"区分大小写"}else{"忽略大小写"};
    if let Some(root)=&draft.name_root {
        let scope=if draft.full_path{"完整路径"}else{"文件名称"};
        push(rows,1,format!("{scope} · {}",case(draft.name_case)),true);
        count+=condition_rows(root,2,rows);
    }
    if !draft.name_only {
        let s=&draft.scope;
        let mut range=vec!["文件内容".to_owned()];
        if s.file_name{range.push("包括文件名".into());}
        if s.folder{range.push("包括所在位置".into());}
        if s.limit_lines{range.push(format!("第 {} 行至 {}",s.first,if s.last.is_empty(){"末尾"}else{&s.last}));}
        if s.per_line{range.push("逐行判断".into());}
        range.push(case(draft.case).into());
        push(rows,1,range.join(" · "),true);
        count+=condition_rows(&draft.root,2,rows);
    }
    let both=if !draft.name_only && draft.name_root.is_some(){" · 名称和正文都要符合"}else{""};
    rows[start].caption=format!("{} · {count} 个具体条件{both}",draft.name).into();
}

pub(super) fn wire(w:&RuleTextImportWindow) {
    let weak=w.as_weak();
    w.on_set_expansion(move|index,expand|{
        if let Some(w)=weak.upgrade() {
            // Publish a new snapshot so the derived visible rows update after a single toggle too.
            let nodes=w.get_tree().iter().map(|mut n|{
                if n.branch && (index == -1 || n.index == index) {n.expanded=expand;}
                n
            }).collect::<Vec<_>>();
            w.set_tree(ModelRc::new(VecModel::from(nodes)));
        }
    });
    w.on_preview_visible(|nodes|{
        let mut visible=vec![];
        let mut hidden=i32::MAX;
        for node in nodes.iter(){
            if node.depth>hidden{continue;}
            hidden=if node.branch && !node.expanded{node.depth}else{i32::MAX};
            visible.push(node);
        }
        ModelRc::new(VecModel::from(visible))
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn import_preview_preserves_scope_and_exclusion() {
        let mut value=condition("All",vec![]);
        let mut excluded=condition("Not",vec![]);
        excluded["children"]=json!([condition("Words",vec!["排除词".into()])]);
        value["children"]=json!([condition("Words",vec!["合同".into()]),excluded]);
        let mut name=name_condition("Contains",".doc");
        name["wholeWords"]=json!(false);
        let saved=json!({"name":"测试","nameCondition":name,"condition":value,"matchCase":true});
        let input=[Checked{label:"x".into(),preview:json!({"kind":"Content"})}];
        assert_eq!(impact(2,Some(&saved),&input),"「测试」将保留名称条件，替换正文条件");
        assert!(impact(3,Some(&saved),&input).contains("追加正文条件"));
        let mut nodes=vec![];
        project(&Draft::open(saved,false).unwrap(),&mut nodes);
        assert!(nodes[0].caption.contains("3 个具体条件"));
        let i=nodes.iter().position(|n|n.caption.contains("排除以下")).unwrap();
        assert!(nodes[i+1].caption.contains("排除词"));
        assert_eq!(nodes[i+1].depth,nodes[i].depth+1);
    }
}
