use crate::{OutlineEntry, TreeBranch, TreeNode, TreeViewState};
use slint::{Model, ModelRc, SharedString, VecModel};
use std::collections::HashMap;

#[derive(Default)]
struct Group {
    direct: usize,
    leaves: usize,
    samples: Vec<String>,
    reveal: bool,
}

fn sample(text: &str) -> String {
    let mut units = 0;
    let mut result = String::new();
    for ch in text.chars() {
        units += ch.len_utf16();
        if units > 24 {
            result.push('…');
            break;
        }
        result.push(if matches!(ch, '\r' | '\n') { ' ' } else { ch });
    }
    result
}

// Outline entries are a preorder snapshot. Fold it backwards once so matching
// below any group opens its ancestors without changing the normal expansion.
pub(crate) fn view(
    source: ModelRc<OutlineEntry>, states: ModelRc<TreeBranch>, query: SharedString,
    selected: SharedString, raw: SharedString, checked: bool, hash_algorithm: bool,
) -> TreeViewState {
    let rows: Vec<_> = source.iter().collect();
    let indexes: HashMap<_, _> = rows.iter().enumerate().map(|(i,r)| (r.key.as_str(),i)).collect();
    let saved: HashMap<_, _> = states.iter().map(|state| (state.key.to_string(),state)).collect();
    let needle: Vec<_> = query.encode_utf16().collect();
    let mut groups: Vec<Group> = (0..rows.len()).map(|_| Group::default()).collect();
    for (i,row) in rows.iter().enumerate().rev() {
        let Some(&parent) = indexes.get(row.parent_key.as_str()) else { continue };
        if parent >= i { continue; }
        let matched = !needle.is_empty() && super::outline::matches(row,&needle,&selected,&raw);
        let (parents, children) = groups.split_at_mut(i);
        let group = &mut parents[parent];
        group.direct += 1;
        group.reveal |= matched || children[0].reveal;
        if row.group {
            group.leaves += children[0].leaves;
            group.samples.splice(0..0, children[0].samples.iter().cloned());
        } else {
            group.leaves += 1;
            let detail = if row.live && row.key == selected { &raw } else { &row.detail };
            group.samples.insert(0, sample(if detail.is_empty() { &row.kind } else { detail }));
        }
        group.samples.truncate(3);
    }
    let mut visible = Vec::new();
    let mut all_rows = Vec::with_capacity(rows.len());
    let mut branches = Vec::new();
    let mut show_children = vec![false;rows.len()];
    let mut current = -1;
    for (i,row) in rows.iter().enumerate() {
        let root = row.parent_key.is_empty();
        let show = root || indexes.get(row.parent_key.as_str()).is_some_and(|&idx|show_children[idx]);
        let group = &groups[i];
        let mut expanded = false;
        if row.group {
            let old = saved.get(row.key.as_str());
            let manual = old.map_or(root, |state|state.manual);
            let temporary = if needle.is_empty() { -1 } else { old.map_or(-1,|state|state.temporary) };
            expanded = match temporary { 0=>false, 1=>true, _=>manual || group.reveal };
            branches.push(TreeBranch { key:row.key.clone(), manual, temporary, expanded });
        }
        show_children[i] = show && expanded;
        if show && row.key == selected { current = visible.len() as i32; }
        let description = if row.group {
            let mut text = format!("{} 个直接条件 / {} 个具体条件",group.direct,group.leaves);
            if !group.samples.is_empty() {
                text.push_str(" · ");
                text.push_str(&group.samples.join(" / "));
            }
            text
        } else {
            let input = if row.live && row.key == selected { &raw } else { &row.detail };
            let mut text = String::new();
            let mut len = 0;
            for ch in input.chars() {
                len += ch.len_utf16();
                if len > 72 { text.push('…'); break; }
                text.push(if matches!(ch,'\r'|'\n') {' '} else {ch});
            }
            text
        };
        let badge = if row.group { row.logic.rsplit(" / ").next().unwrap_or("") } else {
            match row.fields.kind.as_str() {
                "Contains"=>"名称", "StartsWith"=>"开头", "EndsWith"=>"结尾", "Equals"=>"相同",
                "NoExtension"=>"无扩展名", "WordList"=>"词表", "FileHash"=>"校验",
                "FuzzyText"=>"近似", "LegacyWordPattern"|"VisualPattern"|"Pattern"=>"样式",
                "Near"=>"词距", "LegacyMatchedRows"=>"词表行", _=>"词",
            }
        };
        let (status,explanation) = if checked && !row.issue.is_empty() {
            (row.issue.clone(),row.message.clone())
        } else if row.live && row.key==selected && row.fields.kind=="FileHash" && !hash_algorithm {
            ("未选算法".into(),"请选择至少一种校验算法。".into())
        } else if row.live && row.key==selected && row.fields.kind=="FileHash" && raw.is_empty() {
            ("未填校验值".into(),"请填写完整校验值。".into())
        } else if checked && row.source=="待校验" {
            ("输入已检查".into(),"本地输入检查未发现问题；尚未执行来源读取、完整规则编译或匹配。".into())
        } else {
            (row.source.clone(),row.description.clone())
        };
        let node = TreeNode {
            path:row.path.clone(), logic:row.logic.clone(), status, explanation,
            summary:if description.is_empty() {row.kind.clone()} else {format!("{} · {}",row.kind,description).into()},
            key:row.key.clone(), parent_key:row.parent_key.clone(), kind:row.kind.clone(), badge:badge.into(),
            detail:description.into(), group:row.group, expanded,
            depth:if root {0} else {row.path.split('.').count() as i32},
        };
        if show { visible.push(node.clone()); }
        all_rows.push(node);
    }
    TreeViewState {
        all_rows:ModelRc::new(VecModel::from(all_rows)),
        groups:format!("{} 组",crate::result_scope::formatted_count(branches.len() as u64)).into(),
        branches:ModelRc::new(VecModel::from(branches)),
        rows:ModelRc::new(VecModel::from(visible)), current,
    }
}

pub(crate) fn locate(
    rows: ModelRc<OutlineEntry>, states: ModelRc<TreeBranch>, key: SharedString, searching: bool,
) -> ModelRc<TreeBranch> {
    let mut parent = key;
    let mut ancestors = std::collections::HashSet::new();
    // Parents always precede their children in the snapshot.
    for i in (0..rows.row_count()).rev() {
        let Some(row) = rows.row_data(i) else { continue };
        if row.key != parent { continue; }
        if row.parent_key.is_empty() { break; }
        parent = row.parent_key;
        ancestors.insert(parent.to_string());
    }
    let next = states.iter().map(|mut state| {
        if ancestors.contains(state.key.as_str()) {
            if searching { state.temporary = 1; } else { state.manual = true; }
            state.expanded = true;
        }
        state
    }).collect::<Vec<_>>();
    ModelRc::new(VecModel::from(next))
}

// Empty key means all groups. Only the transient layer is editable during a search.
pub(crate) fn expand(
    states: ModelRc<TreeBranch>, key: SharedString, open: bool, searching: bool, reset: bool,
) -> ModelRc<TreeBranch> {
    let next = states.iter().map(|mut state| {
        if reset {
            state.temporary = -1;
        } else if (key.is_empty() || key == state.key) && state.expanded != open {
            if searching { state.temporary = i32::from(open); } else { state.manual = open; }
            state.expanded = open;
        }
        state
    }).collect::<Vec<_>>();
    ModelRc::new(VecModel::from(next))
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{Domain,make_node,outline};

    #[test]
    fn direct_hash_reports_live_inputs_in_tree_and_overview() {
        let root=make_node(1,"FileHash",Domain::Body);
        let entries=ModelRc::new(VecModel::from(outline::entries(&root)));
        for (enabled,value,expected) in [(false,"","未选算法"),(true,"","未填校验值"),(true,"a","待校验")] {
            let result=view(entries.clone(),Default::default(),"".into(),"1".into(),value.into(),false,enabled);
            assert_eq!(result.rows.row_data(0).unwrap().status,expected);
            assert_eq!(result.all_rows.row_data(0).unwrap().status,expected);
        }
    }

    #[test]
    fn filtering_and_locating_preserve_manual_state_and_hidden_rows() {
        let mut root=make_node(1,"All",Domain::Body);
        let mut branch=make_node(2,"Any",Domain::Body);
        let mut word=make_node(3,"Words",Domain::Body);
        word.raw="发票".into();
        branch.children.push(word);
        root.children.push(branch);
        let source=ModelRc::new(VecModel::from(outline::entries(&root)));
        let render=|states,q:&str| view(source.clone(),states,q.into(),"3".into(),"发票".into(),false,true);
        let base=render(Default::default(),"");
        assert_eq!(base.rows.row_count(),2);
        assert_eq!(base.all_rows.row_count(),3);
        assert_eq!(base.current,-1);
        assert!(base.rows.row_data(0).unwrap().summary.contains("发票"));
        let hit=render(base.branches,"发票");
        assert_eq!(hit.current,2);
        let closed=render(expand(hit.branches,"2".into(),false,true,false),"发票");
        assert_eq!(closed.current,-1);
        let shown=render(locate(source.clone(),closed.branches,"3".into(),true),"发票");
        assert_eq!(shown.current,2);
        let cleared=render(shown.branches,"");
        assert_eq!(cleared.current,-1);
        assert_eq!(render(locate(source.clone(),cleared.branches,"3".into(),false),"").current,2);
    }
}
