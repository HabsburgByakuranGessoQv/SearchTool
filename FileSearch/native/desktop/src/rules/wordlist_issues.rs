
//! RuleTextEditorWindow.Issues and RuleTextIssueSelection physical line/column semantics.
use super::*;

pub(crate) fn selection(line:&str,column:i32,span:i32)->Option<Range<usize>> {
    if !(1..=4097).contains(&column) || !(0..=4096).contains(&span) || column+span>4097 {return None;}
    let from=(column-1) as usize;
    let to=from+span as usize;
    // Start rounds down, end rounds up when a UTF-16 boundary splits a scalar.
    let (mut units,mut start)=(0,None);
    for (at,ch) in line.char_indices(){
        if units<=from {start=Some(at);}
        if units>=to {return Some(start?..at);}
        units+=ch.len_utf16();
    }
    if from>units{return None;}
    Some(if from==units{line.len()}else{start?}..line.len())
}

pub(super) fn show(view:&RuleWordListEditorWindow,issues:ModelRc<WordListEditorIssue>){
    let lines=issues.iter().filter(|i|i.line>0).map(|i|i.line).collect::<BTreeSet<_>>();
    view.set_only_issues(false);
    view.set_issue_index(-1);
    view.set_issue_count(if lines.is_empty(){Default::default()}else{paste::grouped_count(lines.len()).into()});
    view.set_issues(issues);
}

impl Document {
    pub(super) fn clear_issues(&mut self,view:&RuleWordListEditorWindow,keep:bool){
        if view.get_issues().row_count()==0{return;}
        let restore=view.get_only_issues() && !view.get_raw_mode();
        if restore && keep && self.selected.is_some_and(|i|self.lines.get(i).is_some_and(|s|!matches_entry(i,s,&view.get_filter().encode_utf16().collect::<Vec<_>>()))){
            view.set_filter("".into());
        }
        show(view,Default::default());
        if restore{self.refresh_visible(view);}
    }

    pub(super) fn locate_issue(&mut self,index:i32,view:&RuleWordListEditorWindow){
        let list=view.get_issues();
        let count=list.row_count();
        if count==0{return;}
        let target=if index<0{
            let first=(view.get_issue_index()+1) as usize;
            (0..count).map(|i|(first+i)%count).find(|&i|list.row_data(i).is_some_and(|row|row.line>0))
        }else{Some(index as usize)};
        let Some(target)=target else{return;};
        let Some(issue)=list.row_data(target) else{return;};
        let Some(i)=usize::try_from(issue.line).ok().and_then(|n|n.checked_sub(1)).filter(|&n|n<self.lines.len()) else{return;};
        view.set_issue_index(target as i32);
        view.invoke_reveal_issue(target as i32);
        self.focus_line(i,true,view);
        if let Some(range)=selection(&self.lines[i],issue.column,issue.span){
            let base=if view.get_raw_mode(){self.lines[..i].iter().map(|line|line.len()+1).sum()}else{0};
            view.invoke_focus_text_selection((base+range.start) as i32,(base+range.end) as i32);
        }
    }
}

pub(super) fn matches_entry(index:usize,line:&str,filter:&[u16])->bool{
    if filter.is_empty() || (index+1).to_string().encode_utf16().eq(filter.iter().copied()){return true;}
    let text=line.encode_utf16().collect::<Vec<_>>();
    text.len()>=filter.len() && unsafe{FindStringOrdinal(FIND_FROMSTART,&text,filter,true)}>=0
}

#[test]
fn entry_filter_uses_ordinal_text_or_exact_physical_line(){
    let found=|q:&str|matches_entry(11,"采购Été𠀀",&q.encode_utf16().collect::<Vec<_>>());
    assert!(found("购éT") && found("𠀀") && found("12"));
    assert!(!found("1") && !found("012") && !found("ete") && !found(" 采购"));
}

#[test]
fn physical_issue_bounds_are_utf16_and_never_split_supplementary_text(){
    let text="甲𠀀b";
    for (column,span,expected) in [(2,1,"𠀀"),(3,1,"𠀀"),(3,0,"𠀀"),(4,6,"b"),(5,0,""),(1,0,"")]{
        assert_eq!(&text[selection(text,column,span).unwrap()],expected);
    }
    for (column,span) in [(0,1),(6,1),(2,-1),(2,4096)]{assert!(selection(text,column,span).is_none());}
}
