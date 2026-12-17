use super::{Domain, Node};
use crate::{OutlineEntry, OutlineHits, OverviewFilter, TreeNode};
use slint::{Model, ModelRc, SharedString};
use windows::Win32::Globalization::{FindStringOrdinal, FIND_FROMSTART};

fn part_text(part:&serde_json::Value,name:bool)->String {
    if name {
        return if part["type"]=="Text"{part["text"].as_str().unwrap_or("")}
            else{super::name_part_label(part["type"].as_str().unwrap_or(""))}.to_owned();
    }
    format!("{}\n{}\n{}",part["text"].as_str().unwrap_or(""),
        part["minimum"].as_u64().unwrap_or(1),part["maximum"].as_u64().unwrap_or(1))
}

// Only the active fragment is edited by Slint. Reuse the surrounding text on
// each keystroke without replacing equal literals in other fragments.
pub(super) fn fragments(n:&Node)->(String,String,String) {
    let name=n.kind()=="Pattern";
    let value=if name {&n.original} else {&n.original["visualPattern"]};
    let Some(parts)=value["parts"].as_array() else { return Default::default(); };
    let sep=if name {" · "} else {"\n"};
    let mut before=String::new();
    let mut middle=String::new();
    let mut after=String::new();
    for (index,part) in parts.iter().enumerate() {
        let text=part_text(part,name);
        match index.cmp(&n.part) {
            std::cmp::Ordering::Less=>{ before.push_str(&text); before.push_str(sep); }
            std::cmp::Ordering::Equal=>middle=if name {text} else {format!("{}\n{}\n{}",n.raw,n.argument,n.end)},
            std::cmp::Ordering::Greater=>{ after.push_str(sep); after.push_str(&text); }
        }
    }
    (before,middle,after)
}

pub(super) fn entries(root: &Node) -> Vec<OutlineEntry> {
    fn visit(n: &Node, path: &str, parent: &str, rows: &mut Vec<OutlineEntry>) {
        let name = n.domain == Domain::Name;
        let all = n.original["requireAll"] == true;
        let kind = match n.kind() {
            "All" => "同时满足", "Any" => "满足其中之一", "Not" => "对整组取反",
            "LineRange" => "限定行范围", "Near" => "两段文字相距", "FuzzyText" => "近似文字",
            "VisualPattern" => "文字组合样式", "FileHash" => "文件校验",
            "LegacyWordPattern" => "词内可变文字", "LegacyMatchedRows" => "按词表行匹配",
            "Contains" => "包含", "StartsWith" => "开头", "EndsWith" => "结尾", "Equals" => "相同",
            "Pattern" => "名称样式", "NoExtension" => "没有扩展名",
            "WordList" if name => "本地词表", "WordList" if all => "词表所有词", "WordList" => "词表任一词",
            "Words" if all => "包含所有词", "Words" => "包含任一词", _ => "待补全条件",
        };
        let op = match n.kind() {
            "All" => "AND", "Any" => "OR", "Not" => "NOT", "LineRange" => "行范围", _ => "",
        };
        let logic = match (parent, op) {
            ("", _) => op.to_owned(), (_, "") => parent.to_owned(), _ => format!("{parent} / {op}"),
        };
        let detail = match n.kind() {
            "All" | "Any" | "Not" => format!("{} 个直接条件", n.children.len()),
            "LegacyMatchedRows" => format!("{} 行", n.children.len()),
            "LineRange" => format!("{}\n{}", n.argument, n.end),
            "WordList" => n.original["wordList"]["path"].as_str().unwrap_or("未选择词表").to_owned(),
            "Pattern" | "VisualPattern" => {
                let (before,middle,after)=fragments(n);
                before+&middle+&after
            }
            "Near"=>format!("{}\n{}",n.raw,n.argument),
            "FileHash" if !path.is_empty()=>"只允许根级文件校验".into(),
            "FileHash" if n.original["fileHash"]["source"]!="Values"=>
                n.original["fileHash"]["reference"]["path"].as_str().unwrap_or("").to_owned(),
            _ => n.raw.clone(),
        };
        let (source,description)=super::input_check::source(n,path.is_empty());
        rows.push(OutlineEntry {
            fields:super::full::fields(n),
            source:source.into(), description:description.into(), issue:Default::default(), message:Default::default(),
            key: n.key.to_string().into(), kind: kind.into(), detail: detail.into(),
            path: if path.is_empty() { "根" } else { path }.into(),
            logic: if logic.is_empty() { "根" } else { &logic }.into(),
            group: !op.is_empty(),
            parent_key: "".into(),
            live: matches!(n.kind(), "Words" | "Near" | "FuzzyText" | "Contains" | "StartsWith" | "EndsWith" | "Equals" |
                "LineRange" | "VisualPattern" | "Pattern") ||
                (path.is_empty() && n.kind()=="FileHash" && n.original["fileHash"]["source"]=="Values"),
        });
        if n.kind()=="LegacyMatchedRows" { return; }
        for (i, child) in n.children.iter().enumerate() {
            let sub = if path.is_empty() { (i+1).to_string() } else { format!("{path}.{}", i+1) };
            let index = rows.len();
            visit(child, &sub, &logic, rows);
            rows[index].parent_key = n.key.to_string().into();
        }
    }
    let mut rows = vec![];
    visit(root, "", "", &mut rows);
    rows
}

pub(super) fn matches(row: &OutlineEntry, query: &[u16], selected: &SharedString, raw: &SharedString) -> bool {
    if query.is_empty() { return true; }
    let contains = |text: &[u16]| !text.is_empty() && unsafe { FindStringOrdinal(FIND_FROMSTART, text, query, true) } >= 0;
    let detail = if row.live && row.key == *selected { raw } else { &row.detail };
    let mut text: Vec<_> = row.kind.encode_utf16().collect();
    let start = text.len();
    text.push(10);
    text.extend(detail.encode_utf16());
    if !contains(&text) && !contains(&row.logic.encode_utf16().collect::<Vec<_>>())
        && !contains(&row.path.encode_utf16().collect::<Vec<_>>()) {
        if detail.is_empty() { return false; }
        text.truncate(start);
        text.extend(" · ".encode_utf16());
        text.extend(detail.encode_utf16().take(72).map(|u| if matches!(u, 10|13) { 32 } else { u }));
        if detail.encode_utf16().nth(72).is_some() { text.push(0x2026); }
        if !contains(&text) { return false; }
    }
    true
}

pub(crate) fn limit(text: SharedString) -> SharedString {
    let mut units = 0;
    for (at, ch) in text.char_indices() {
        units += ch.len_utf16();
        if units > 256 { return text[..at].into(); }
    }
    text
}

pub(crate) fn find(rows: ModelRc<OutlineEntry>, query: SharedString, selected: SharedString, raw: SharedString,
                   summary: ModelRc<TreeNode>, filter: OverviewFilter, order: i32) -> OutlineHits {
    let query: Vec<_> = query.encode_utf16().collect();
    let extra: Vec<_> = filter.query.encode_utf16().collect();
    let scope = if filter.group.is_empty() { None } else {
        rows.iter().find(|row| row.key == filter.group && row.group).map(|row| row.path)
    };
    let prefix = scope.as_ref().filter(|s| s.as_str() != "根").map(|p| format!("{p}."));
    let logic = ["", "AND", "OR", "NOT"].get(filter.logic as usize).copied().unwrap_or("");
    let mut hits = Vec::new();
    let mut overview = Vec::new();
    let mut selected_index = -1;
    let mut active_group = SharedString::default();
    for (index, row) in rows.iter().enumerate() {
        if row.key == selected {
            selected_index = index as i32;
            active_group = if row.group { row.key.clone() } else { row.parent_key.clone() };
        }
        if !matches(&row, &query, &selected, &raw) { continue; }
        hits.push(row.key.clone());
        if (filter.kind == 0 && row.group) || (filter.kind == 1 && !row.group)
            || (!logic.is_empty() && !row.logic.split(" / ").any(|part| part == logic))
            || prefix.as_ref().is_some_and(|p| Some(&row.path) != scope.as_ref() && !row.path.starts_with(p.as_str()))
            || !matches(&row, &extra, &selected, &raw) { continue; }
        if let Some(item) = summary.row_data(index).filter(|item| item.key == row.key) {
            overview.push(item);
        }
    }
    // Sort the projection only. F3 and structural edits retain preorder.
    if (1..=4).contains(&order.unsigned_abs()) {
        let keys: Vec<Vec<u16>> = overview.iter().map(|item| {
            let value = match order.unsigned_abs() {
                1 => &item.summary, 2 => &item.kind, 3 => &item.path, _ => &item.status,
            };
            value.encode_utf16().collect()
        }).collect();
        let mut indices: Vec<_> = (0..overview.len()).collect();
        indices.sort_by(|&a,&b| {
            let cmp = crate::rule_wordlist_editor::compare_wordlist_text(&keys[a],&keys[b]);
            if order < 0 { cmp.reverse() } else { cmp }
        });
        overview = indices.into_iter().map(|i|overview[i].clone()).collect();
    }
    let overview_index = overview.iter().position(|item| item.key == selected).map_or(-1,|i| i as i32);
    let mut status = format!("显示 {} 项", crate::result_scope::formatted_count(overview.len() as u64));
    if let Some(path) = &scope { status.push_str(&format!(" · 组 {path}")); }
    if selected_index >= 0 && overview_index < 0 { status.push_str(" · 当前项未显示"); }
    let count = hits.len();
    let current = hits.iter().position(|k| *k == selected);
    let label = if query.is_empty() { "个条件" } else { "个匹配" };
    let suffix = if !query.is_empty() && current.is_none() { " · 当前编辑不在筛选结果中" } else { "" };
    let mut result = OutlineHits {
        selected_index, overview_index, active_group,
        scoped: scope.is_some(), status: status.into(),
        overview: ModelRc::new(slint::VecModel::from(overview)),
        hint: format!("{} {label}{suffix}", crate::result_scope::formatted_count(count as u64)).into(),
        ..Default::default()
    };
    if count > 0 {
        result.previous = hits[current.map_or(count-1, |i| (i+count-1)%count)].clone();
        result.next = hits[current.map_or(0, |i| (i+1)%count)].clone();
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::make_node;
    use slint::VecModel;
    #[test]
    fn sorting_changes_only_the_grid_and_keeps_equal_keys_stable() {
        let mut root=make_node(1,"All",Domain::Body);
        for (key,text) in [(2,"B"),(3,"A"),(4,"A")] {
            let mut leaf=make_node(key,"Words",Domain::Body);
            leaf.raw=text.into();
            root.children.push(leaf);
        }
        let rows=ModelRc::new(VecModel::from(entries(&root)));
        let projection=super::super::tree::view(rows.clone(),Default::default(),"".into(),"2".into(),"B".into(),false,true);
        for (order,expected,index) in [(1,["3","4","2"],2),(-1,["2","3","4"],0),(4,["2","3","4"],0)] {
            let result=find(rows.clone(),"".into(),"2".into(),"B".into(),projection.all_rows.clone(),Default::default(),order);
            assert_eq!(result.overview.iter().map(|r|r.key.to_string()).collect::<Vec<_>>(),expected);
            assert_eq!(result.overview_index,index);
            assert_eq!(result.next.as_str(),"3");
            assert_eq!(result.previous.as_str(),"1");
        }
    }

    #[test]
    fn pattern_fragments_preserve_repeated_literals_and_legacy_labels() {
        let mut n=make_node(1,"Pattern",Domain::Name);
        n.original["parts"]=serde_json::json!([
            {"type":"LegacyWordStart"},{"type":"Text","text":"票"},{"type":"OneCharacter"},
            {"type":"Text","text":"票"},{"type":"LegacyWordEnd"}]);
        n.part=3;
        let (before,current,after)=fragments(&n);
        assert_eq!(current,"票");
        assert_eq!(before+"据"+&after,"词语开头 · 票 · 一个字符 · 据 · 词语结尾");
        assert_eq!(entries(&n)[0].source.as_str(),"来源受保护");
    }

    #[test]
    fn query_limit_does_not_split_surrogate_pairs() {
        let prefix = "甲".repeat(255);
        assert_eq!(limit(format!("{prefix}😀").into()).as_str(),prefix);
        assert_eq!(limit("😀".repeat(128).into()).as_str(),"😀".repeat(128));
    }

    #[test]
    fn overview_intersection_does_not_change_navigation() {
        let mut root = make_node(1,"All",Domain::Name);
        for k in 1..=10 {
            let mut group = make_node(k*2,"Any",Domain::Name);
            let mut leaf = make_node(k*2+1,"Contains",Domain::Name);
            leaf.raw = format!("发票{k}");
            group.children.push(leaf);
            root.children.push(group);
        }
        let items = entries(&root);
        let summary: ModelRc<_> = ModelRc::new(VecModel::from(items.iter().map(|r| TreeNode {
            key:r.key.clone(), ..Default::default()
        }).collect::<Vec<_>>()));
        let rows: ModelRc<_> = ModelRc::new(VecModel::from(items));
        let run = |kind,logic,group:&str,q:&str| find(rows.clone(),"发票".into(),"5".into(),"发票2".into(),
            summary.clone(), OverviewFilter {kind,logic,group:group.into(),query:q.into()},0);
        let hit = run(0,2,"2","票1");
        assert_eq!(hit.status.as_str(),"显示 1 项 · 组 1 · 当前项未显示");
        assert_eq!(hit.overview.row_data(0).unwrap().key.as_str(),"3");
        assert_eq!(hit.active_group.as_str(),"4");
        assert_eq!(hit.next.as_str(),"7");
        assert_eq!(run(1,0,"","").overview.row_count(),0);
        assert_eq!(run(2,3,"","").overview.row_count(),0);
        assert_eq!(run(2,1,"","").overview_index,1);
        assert_eq!(run(0,0,"","").overview.row_count(),10);
    }

    #[test]
    fn wraps_in_tree_order_and_includes_unsaved_text() {
        let mut root = make_node(1, "All", Domain::Body);
        root.children.clear();
        for (key, word) in [(2,"甲\n乙\n丙\n发票A"),(3,"空白"),(4,"发票B")] {
            let mut child = make_node(key, "Words", Domain::Body);
            child.raw = word.into();
            root.children.push(child);
        }
        let rows: ModelRc<_> = ModelRc::new(VecModel::from(entries(&root)));
        let run = |q:&str, k:&str, value:&str| find(rows.clone(),q.into(),k.into(),value.into(),Default::default(),Default::default(),0);
        let hit = run("发票","3","空白");
        assert_eq!(hit.hint.as_str(),"2 个匹配 · 当前编辑不在筛选结果中");
        assert_eq!((hit.previous.as_str(),hit.next.as_str(),hit.selected_index),("4","2",2));
        let hit = run("发票","2","发票A");
        assert_eq!((hit.previous.as_str(),hit.next.as_str()),("4","4"));
        assert_eq!(run("发票","3","发票C").hint.as_str(),"3 个匹配");
        assert_eq!(run("发票a","2","删去").next.as_str(),"");
        assert_eq!(run("发票a","1","").next.as_str(),"2");
        assert_eq!(run("","1","").previous.as_str(),"4");
        assert_eq!(run("and","1","").hint.as_str(),"4 个匹配");
        assert_eq!(run("3","1","").previous.as_str(),"4");
        assert_eq!(run("甲 乙","1","").next.as_str(),"2");
        assert_eq!(run("   ","1","").next.as_str(),"");
        assert_eq!(root.children[1].raw,"空白");
    }
}
