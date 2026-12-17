//! The full editor and single-node editor share the same draft and save path.
use super::{Draft, Form, Node, Result, require};
use crate::{FullFields, SearchWindow};
use slint::Model;
use crate::FullPart;

#[derive(Clone,Debug,PartialEq,Eq)]
struct PartEdit { index:usize,kind:String,text:String,min:String,max:String }

pub(super) fn fragment_rows(n:&Node,out:&mut Vec<Vec<FullPart>>){
    out.push(parts(n));
    if n.kind()!="LegacyMatchedRows"{for child in &n.children{fragment_rows(child,out);}}
}
fn parts(n:&Node)->Vec<FullPart>{
    let visual=n.kind()=="VisualPattern";
    if !visual && n.kind()!="Pattern"{return Default::default();}
    let source=if visual{&n.original["visualPattern"]}else{&n.original};
    let rows=source["parts"].as_array().into_iter().flatten().enumerate().map(|(i,part)|{
        let kind=part[if visual{"kind"}else{"type"}].as_str().unwrap_or("");
        let label=if visual{super::visual_label(kind)}else{super::name_part_label(kind)};
        let index=if visual{super::VISUAL_KINDS.iter().position(|(k,_)|*k==kind)}
            else{["Text","AnyText","OneCharacter"].iter().position(|k|*k==kind)};
        FullPart{kind:kind.into(),kind_index:index.map_or(-1,|i|i as i32),label:label.into(),literal:matches!(kind,"Literal"|"Text"),
            text:if i==n.part{n.raw.as_str()}else{part["text"].as_str().unwrap_or("")}.into(),
            minimum:if i==n.part{n.argument.clone()}else{part["minimum"].to_string()}.into(),
            maximum:if i==n.part{n.end.clone()}else{part["maximum"].to_string()}.into(),dirty:false}
    }).collect::<Vec<_>>();
    rows
}

#[derive(Clone,Debug,PartialEq,Eq)]
pub(crate) struct Patch {
    key:String, kind:String, text:String, argument:String, end:String,
    choice:String, all:bool, whole:bool, separate:bool, part:i32,
    anchors:Option<(bool,bool,bool)>,parts:Vec<PartEdit>,
}

pub(super) fn fields(n:&Node)->FullFields {
    let part_text=match n.kind() {
        "Pattern"=>n.original["parts"][n.part]["type"]=="Text",
        "VisualPattern"=>n.original["visualPattern"]["parts"][n.part]["kind"]=="Literal",
        _=>false,
    };
    FullFields {
        kind:n.kind().into(), text:n.raw.clone().into(), argument:n.argument.clone().into(),
        end:n.end.clone().into(), choice:n.choice.clone().into(), all:n.original["requireAll"]==true,
        whole:n.original["wholeWords"]==true, separate:n.separate, part:n.part as i32, part_text,
        dirty:false,
        from_start:n.original["fromStart"]==true,to_end:n.original["toEnd"]==true,
        across:n.original["visualPattern"]["acrossLines"]==true,
    }
}

pub(crate) fn collect(ui:&SearchWindow)->Vec<Patch> {
    let models=ui.get_full_part_models();
    ui.get_outline_entries().iter().enumerate().filter(|(_,row)|row.fields.dirty).map(|(index,row)| {
        let parts=models.row_data(index).map(|m|m.parts).unwrap_or_default();
        let f=row.fields;
        Patch {key:row.key.to_string(),kind:f.kind.to_string(),text:f.text.to_string(),
            argument:f.argument.to_string(),end:f.end.to_string(),choice:f.choice.to_string(),
            all:f.all,whole:f.whole,separate:f.separate,part:f.part,
            anchors:Some((f.from_start,f.to_end,f.across)),
            parts:parts.iter().enumerate().filter(|(_,p)|p.dirty)
                .map(|(index,p)|PartEdit{index,kind:p.kind.into(),text:p.text.into(),min:p.minimum.into(),max:p.maximum.into()}).collect()}
    }).collect()
}

fn fragment_search(parts:impl Iterator<Item=FullPart>,active:usize,visual:bool)->(String,String,String){
    let sep=if visual{"\n"}else{" · "};
    let mut result=(String::new(),String::new(),String::new());
    for (i,p) in parts.enumerate(){
        let text=if visual{
            format!("{}\n{}\n{}",p.text,p.minimum,p.maximum)
        }else if p.kind=="Text"{p.text.to_string()}else{super::name_part_label(p.kind.as_str()).to_owned()};
        match i.cmp(&active){
            std::cmp::Ordering::Less=>{result.0.push_str(&text);result.0.push_str(sep);}
            std::cmp::Ordering::Equal=>result.1=text,
            std::cmp::Ordering::Greater=>{result.2.push_str(sep);result.2.push_str(&text);}
        }
    }
    result
}

pub(crate) fn edit(ui:&SearchWindow,index:i32,key:slint::SharedString,field:slint::SharedString,value:slint::SharedString) {
    if !ui.get_rule_editable() || ui.get_busy() || !ui.get_rule_full() {return;}
    let rows=ui.get_outline_entries();
    let Some(mut row)=rows.row_data(index as usize) else {return;};
    if row.key!=key {return;}
    let Some(model)=ui.get_full_part_models().row_data(index as usize) else{return;};
    let mut f=row.fields;
    if ui.get_rule_key()==key {
        f.text=ui.get_rule_words(); f.argument=ui.get_rule_argument(); f.end=ui.get_rule_end();
        f.choice=ui.get_rule_choice(); f.all=ui.get_rule_all(); f.whole=ui.get_rule_whole(); f.separate=ui.get_rule_separate();
    }
    let mut field=field.as_str();
    let mut other=false;
    if let Some((index,name))=field.split_once(':'){
        let Ok(index)=index.parse::<usize>() else{return};
        let Some(mut part)=model.parts.row_data(index) else{return};
        match name{
            "kind"=>{
                let Ok(choice)=value.parse::<usize>() else{return};
                let kind=if f.kind=="VisualPattern"{super::VISUAL_KINDS.get(choice).map(|x|x.0)}
                    else{["Text","AnyText","OneCharacter"].get(choice).copied()};
                let Some(kind)=kind else{return};
                part.kind=kind.into();
                part.kind_index=choice as i32;
                part.literal=matches!(kind,"Text"|"Literal");
                if index==f.part as usize{f.part_text=part.literal;}
            }
            "text" if part.literal=>part.text=value.clone(),
            "argument"=>part.minimum=value.clone(),
            "end"=>part.maximum=value.clone(),
            _=>return,
        }
        part.dirty=true;
        model.parts.set_row_data(index,part);
        other=index!=f.part as usize;
        field=name;
    }
    match field {
        _ if other || field=="kind"=>{},
        "start"=>f.from_start=value=="1","finish"=>f.to_end=value=="1","across"=>f.across=value=="1",
        "text"=>f.text=value, "argument"=>f.argument=value, "end"=>f.end=value, "choice"=>f.choice=value,
        "whole"=>f.whole=value=="1", "all"=>f.all=value=="1", "separate"=>f.separate=value=="1",
        _=>return,
    }
    if ui.get_rule_key()==key {
        if field=="start"{ui.set_rule_pattern_start(f.from_start);}
        if field=="finish"{ui.set_rule_pattern_end(f.to_end);}
        if field=="across"{ui.set_rule_across_lines(f.across);}
        ui.set_rule_words(f.text.clone());
        ui.set_rule_argument(f.argument.clone()); ui.set_rule_end(f.end.clone());
        ui.set_rule_choice(f.choice.clone()); ui.set_rule_all(f.all);
        ui.set_rule_whole(f.whole); ui.set_rule_separate(f.separate);
    }
    row.detail=match f.kind.as_str() {
        "Near"=>format!("{}\n{}",f.text,f.argument).into(),
        "LineRange"=>format!("{}\n{}",f.argument,f.end).into(),
        "VisualPattern"|"Pattern"=>{
            let (before,current,after)=fragment_search(model.parts.iter(),f.part as usize,f.kind=="VisualPattern");
            if ui.get_rule_key()==key {
                ui.set_fragment_before(before.clone().into());
                ui.set_fragment_current(current.clone().into());
                ui.set_fragment_after(after.clone().into());
                ui.set_rule_part_text(f.part_text);
            }
            (before+&current+&after).into()
        }
        "WordList"=>row.detail,
        _=>f.text.clone(),
    };
    match f.kind.as_str() {
        "Words"=>row.kind=if f.all {"包含所有词"}else{"包含任一词"}.into(),
        "WordList" if !ui.get_rule_name_domain()=>row.kind=if f.all {"词表所有词"}else{"词表任一词"}.into(),
        _=>{}
    }
    f.dirty=true;
    row.fields=f;
    rows.set_row_data(index as usize,row);
    ui.set_input_summary(Default::default());
    ui.set_rule_content_dirty(true);
}

impl Draft {
    pub(super) fn apply(&mut self,form:Form)->Result<()> {
        self.apply_fields(form,false)
    }

    pub(super) fn apply_for_inspection(&mut self,form:Form)->Result<()> {
        self.apply_fields(form,true)
    }

    fn apply_fields(&mut self,mut form:Form,inspect:bool)->Result<()> {
        if form.patches.is_empty() {return self.apply_current(form,inspect);}
        // All edited siblings commit together, leaving the draft intact on error.
        let mut candidate=self.clone();
        let selected=candidate.selected;
        for patch in std::mem::take(&mut form.patches) {
            let key=patch.key.parse::<u64>()?;
            let mut edited=false;
            let n=candidate.active_mut().find_mut(key).ok_or("完整条件中的节点已变化。")?;
            require(n.kind()==patch.kind && n.part as i32==patch.part,"条件选择已变化。")?;
            let visual=n.kind()=="VisualPattern";
            for p in &patch.parts {
                require(if visual{super::VISUAL_KINDS.iter().any(|(k,_)|*k==p.kind.as_str())}
                    else{n.kind()=="Pattern" && matches!(p.kind.as_str(),"Text"|"AnyText"|"OneCharacter")},"片段选择已变化。")?;
                let group=if visual{&mut n.original["visualPattern"]}else{&mut n.original};
                let part=group["parts"].get_mut(p.index).ok_or("片段不存在")?;
                let kind=if visual{"kind"}else{"type"};
                let literal=matches!(p.kind.as_str(),"Text"|"Literal");
                if part[kind]!=p.kind {
                    part[kind]=serde_json::json!(p.kind);
                    if !literal{part["text"]=serde_json::json!("");}
                    edited=true;
                }
                if p.index==n.part{continue;}
                if literal{part["text"]=serde_json::json!(p.text);}
                if visual {
                    let range=super::visual_count(&p.min).ok().zip(super::visual_count(&p.max).ok())
                        .filter(|(min,max)|min<=max && (1..=64).contains(max))
                        .ok_or_else(||format!("第 {} 个片段：请检查最少和最多次数",p.index+1))?;
                    part["minimum"]=serde_json::json!(range.0);
                    part["maximum"]=serde_json::json!(range.1);
                }
                edited=true;
            }
            if edited{candidate.dirty=true;candidate.check=None;}
            if key==selected {continue;}
            let n=candidate.active().find(key).ok_or("完整条件中的节点已变化。")?;
            require(key!=selected && n.kind()==patch.kind && n.part as i32==patch.part,"条件选择已变化。")?;
            let mut sibling=form.clone();
            sibling.key=patch.key;
            sibling.words=patch.text;
            sibling.argument=patch.argument;
            sibling.end=patch.end;
            sibling.choice=patch.choice;
            sibling.require_all=patch.all;
            sibling.whole_words=patch.whole;
            sibling.separate=patch.separate;
            sibling.pattern_start=n.original["fromStart"]==true;
            sibling.pattern_end=n.original["toEnd"]==true;
            sibling.across_lines=n.original["visualPattern"]["acrossLines"]==true;
            if let Some((start,end,across))=patch.anchors{
                sibling.pattern_start=start;sibling.pattern_end=end;sibling.across_lines=across;
            }
            sibling.hashes=super::hash_flags(&n.original);
            candidate.select(key);
            candidate.apply_current(sibling,inspect)?;
        }
        candidate.select(selected);
        candidate.apply_current(form,inspect)?;
        *self=candidate;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{Book,condition,tests::form,visual_count};
    use serde_json::json;

    #[test]
    fn full_relation_commits_siblings_together_and_undo_preserves_text() {
        use super::super::{Action,name_condition};
        let mut names=name_condition("Any","");
        names["children"]=json!([name_condition("Contains","甲"),name_condition("StartsWith","乙")]);
        let rule=json!({"id":"registered","name":"名称规则","condition":condition("Words",vec![]),
            "nameOnly":true,"nameCondition":names,"matchCase":false});
        let mut book=Book::default();
        book.load_target(json!({"token":"A".repeat(64),"rules":[rule]}),Some("registered")).unwrap();
        let draft=book.draft.as_ref().unwrap();
        let mut input=form(draft);
        let key=draft.active().children[1].key;
        for (node,text) in draft.active().children.iter().zip(["采购","合同"]) {
            input.patches.push(Patch{key:node.key.to_string(),kind:node.kind().into(),text:text.into(),
                argument:"".into(),end:"".into(),choice:"Similar".into(),all:false,whole:false,separate:false,
                part:0,anchors:None,parts:vec![]});
        }
        let change=|previous:&str|Action::FullRelation(key.to_string(),previous.into(),"EndsWith".into(),input.clone());
        assert!(book.local(change("Equals")).is_err());
        assert_eq!(book.draft.as_ref().unwrap().active().children[0].raw,"甲");
        book.local(change("StartsWith")).unwrap();
        let draft=book.draft.as_mut().unwrap();
        assert_eq!(draft.selected,key);
        assert_eq!(draft.active().children[1].kind(),"EndsWith");
        draft.structural(5).unwrap();
        assert_eq!(draft.active().children[1].kind(),"StartsWith");
        assert_eq!(draft.active().children[0].raw,"采购");
        assert_eq!(draft.active().children[1].raw,"合同");
        draft.structural(6).unwrap();
        assert_eq!(draft.value().unwrap()["nameCondition"]["children"][1]["type"],"EndsWith");
    }

    #[test]
    fn fragment_search_includes_collapsed_raw_text_like_wpf(){
        let literal=FullPart{kind:"Literal".into(),literal:true,text:"末".into(),minimum:"1".into(),maximum:"2".into(),..Default::default()};
        let digit=FullPart{kind:"Digit".into(),literal:false,..literal.clone()};
        let (left,mid,right)=fragment_search([literal.clone(),digit,literal].into_iter(),1,true);
        assert_eq!(left,"末\n1\n2\n");
        assert_eq!(mid,"末\n1\n2");
        assert_eq!(right,"\n末\n1\n2");
        for invalid in ["","+1","000","１"," 2"]{assert!(visual_count(invalid).is_err());}
        assert_eq!(visual_count("01"),Ok(1));
    }

    #[test]
    fn repeated_fragments_commit_before_move_and_reject_invalid_noncurrent_ranges(){
        use super::super::{visual_part,Action};
        let mut style=condition("VisualPattern",vec![]);
        style["visualPattern"]=json!({"acrossLines":false,"parts":[visual_part("Literal","甲"),visual_part("Literal","甲")]});
        let rule=json!({"id":"registered","name":"原规则","condition":style,"matchCase":false});
        let mut book=Book::default();
        book.load_target(json!({"token":"A".repeat(64),"rules":[rule]}),Some("registered")).unwrap();
        let d=book.draft.as_ref().unwrap();
        let key=d.selected.to_string();
        let mut input=form(d);
        input.words="首".into();
        input.patches.push(Patch{key:key.clone(),kind:"VisualPattern".into(),text:"首".into(),
            argument:"1".into(),end:"1".into(),choice:"Similar".into(),all:false,whole:false,separate:false,
            part:0,anchors:None,parts:vec![PartEdit{index:1,kind:"Literal".into(),text:"末".into(),min:"1".into(),max:"错".into()}]});
        assert!(book.local(Action::FullPart(key.clone(),1,"up".into(),input.clone())).is_err());
        assert_eq!(book.draft.as_ref().unwrap().active().raw,"甲");
        input.patches[0].parts[0].max="3".into();
        book.local(Action::FullPart(key,1,"up".into(),input)).unwrap();
        let d=book.draft.as_ref().unwrap();
        let parts=&d.active().original["visualPattern"]["parts"];
        assert_eq!(parts[0]["text"],"末");
        assert_eq!(parts[0]["maximum"],3);
        assert_eq!(parts[1]["text"],"首");
        assert_eq!(d.active().part,0);
    }

    #[test]
    fn invalid_sibling_range_reveals_its_own_field_and_cannot_be_saved() {
        use super::super::{visual_part,TrialInputError,RuleValidationFocus,Action};
        let mut group=condition("All",vec![]);
        let mut style=condition("VisualPattern",vec![]);
        style["visualPattern"]=json!({"acrossLines":false,"parts":[visual_part("Literal","甲")]});
        group["children"]=json!([condition("Words",vec!["乙".into()]),style]);
        let rule=json!({"id":"registered","name":"原规则","condition":group,"matchCase":false});
        let snapshot=json!({"token":"A".repeat(64),"rules":[rule]});
        let mut book=Book::default();
        book.load_target(snapshot.clone(),Some("registered")).unwrap();
        let draft=book.draft.as_ref().unwrap();
        let key=draft.active().children[1].key;
        let mut input=form(draft);
        input.patches.push(Patch{key:key.to_string(),kind:"VisualPattern".into(),text:"新".into(),
            argument:"2".into(),end:"错".into(),choice:"Similar".into(),all:false,whole:false,separate:false,part:0,anchors:None,parts:vec![]});
        let error=book.trial_current(input,snapshot).unwrap_err();
        let issue=error.downcast_ref::<TrialInputError>().unwrap();
        assert!(issue.reveal_node);
        assert_eq!(issue.focus,RuleValidationFocus::End);
        let draft=book.draft.as_ref().unwrap();
        assert_eq!(draft.selected,key);
        assert_eq!(draft.active().find(key).unwrap().end,"错");
        assert!(draft.value().is_err());
        book.local(Action::CheckInputs(form(draft))).unwrap();
        let draft=book.draft.as_ref().unwrap();
        assert_eq!(draft.check.as_ref().unwrap().first,Some(key));
        let mut fixed=form(draft);
        fixed.end="3".into();
        book.local(Action::CheckInputs(fixed)).unwrap();
        let draft=book.draft.as_ref().unwrap();
        assert!(draft.check.as_ref().unwrap().errors.is_empty());
        let saved=draft.value().unwrap();
        let part=&saved["condition"]["children"][1]["visualPattern"]["parts"][0];
        assert_eq!(part["maximum"],3);
        assert_eq!(part["text"],"新");
    }

    #[test]
    fn sibling_edits_are_atomic_and_trial_does_not_write_back() {
        let mut group=condition("All",vec![]);
        group["children"]=json!([condition("Words",vec!["甲".into()]),condition("Words",vec!["乙".into()])]);
        let rule=json!({"id":"registered","name":"原规则","condition":group,"matchCase":false});
        let snapshot=json!({"token":"A".repeat(64),"rules":[rule]});
        let mut book=Book::default();
        book.load_target(snapshot.clone(),Some("registered")).unwrap();
        let draft=book.draft.as_mut().unwrap();
        let mut input=form(draft);
        for (n,text) in draft.active().children.iter().zip(["改甲","改乙"]) {
            input.patches.push(Patch{key:n.key.to_string(),kind:"Words".into(),text:text.into(),
                argument:String::new(),end:String::new(),choice:"Similar".into(),all:false,whole:true,separate:false,part:0,anchors:None,parts:vec![]});
        }
        let mut stale=input.clone();
        stale.patches[1].key="999".into();
        assert!(draft.apply(stale).is_err());
        assert_eq!(draft.active().children[0].raw,"甲");
        let trial=book.trial_current(input.clone(),snapshot).unwrap();
        assert_eq!(trial["condition"]["children"][0]["words"],json!(["改甲"]));
        assert_eq!(trial["condition"]["children"][1]["words"],json!(["改乙"]));
        let draft=book.draft.as_mut().unwrap();
        assert_eq!(draft.active().children[1].raw,"乙");
        let selected=draft.selected;
        draft.apply(input).unwrap();
        assert_eq!(draft.selected,selected);
        assert_eq!(draft.active().children[1].raw,"改乙");
        assert!(draft.dirty);
    }
}
