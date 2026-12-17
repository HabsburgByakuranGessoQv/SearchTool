// Reversible edits retain only detached nodes. Moving an item never rewinds
// text typed on it or on its siblings after the move.
use super::{Domain, Draft, Node, Result, make_node, require};

#[derive(Clone,Default)]
pub(super) struct History {
    undo:Vec<Change>,
    redo:Vec<Change>,
    moving:Option<u64>,
}

#[derive(Clone)]
enum Change {
    Row { parent:u64, slot:usize, key:u64, detached:Option<Box<Node>>, count:usize },
    Shift { key:u64, from:(u64,usize), to:(u64,usize) },
    Replace(Box<Node>),
    MatchAll { key: u64, value: bool },
    Relation { key: u64, target: String, wrapper: Option<(u64, String)> },
    Wrap { key:u64, child:u64, shell:Option<Box<Node>> },
}

impl Node {
    pub(super) fn heading(&self,key:u64)->(String,String,String) {
        fn visit<'a>(node:&'a Node,key:u64,path:&mut Vec<(&'a Node,usize)>)->bool {
            if node.key==key { return true; }
            for (slot,child) in node.children.iter().enumerate() {
                path.push((node,slot+1));
                if visit(child,key,path) { return true; }
                path.pop();
            }
            false
        }
        let mut path=Vec::new();
        if !visit(self,key,&mut path) { return Default::default(); }
        let current=path.last().map_or(self,|(parent,index)|&parent.children[*index-1]);
        let mut labels=Vec::new();
        for node in path.iter().map(|(node,_)|*node).chain(std::iter::once(current)) {
            match node.kind() {
                "All"=>labels.push("AND"),"Any"=>labels.push("OR"),
                "Not"=>labels.push("NOT"),"LineRange"=>labels.push("行范围"),_=>()
            }
        }
        let logic=if labels.is_empty(){"根".to_owned()}else{labels.join(" / ")};
        let number=if path.is_empty(){"根".to_owned()}else{
            path.iter().map(|(_,n)|n.to_string()).collect::<Vec<_>>().join(".")
        };
        let count=if matches!(current.kind(),"All"|"Any"|"Not"|"LineRange"){
            format!(" · {} 个条件",current.children.len())
        }else{String::new()};
        (path.last().map(|(p,_)|p.key.to_string()).unwrap_or_default(),
         format!("所属路径：{logic} · {number}"),count)
    }
    fn group(&self)->bool { matches!(self.kind(),"All"|"Any") }
    fn restricted(&self)->bool {
        matches!(self.kind(),"LegacyMatchedRows"|"FileHash") || self.children.iter().any(Self::restricted)
    }
    fn portable(&self)->bool {
        (match self.domain {
            Domain::Name=>matches!(self.kind(),"WordList"|"Contains"|"StartsWith"|"EndsWith"|"Equals"|"NoExtension"|"All"|"Any"|"Not"|"Pattern"),
            Domain::Body=>matches!(self.kind(),"Words"|"WordList"|"All"|"Any"|"Not"|"Near"|"FuzzyText"|"LineRange"|"VisualPattern"),
        }) && self.children.iter().all(Self::portable)
    }
    fn position(&self,key:u64)->Option<(u64,usize)>{
        let p=self.parent(key)?;
        Some((p.key,p.children.iter().position(|n|n.key==key)?))
    }
    fn renumber(&mut self,next:&mut u64){
        self.key=*next;*next+=1;
        for child in &mut self.children{child.renumber(next);}
    }
}

pub(super) fn literal(kind: &str) -> bool {
    matches!(kind, "Contains" | "StartsWith" | "EndsWith" | "Equals")
}

impl Change {
    fn retained(&self)->usize {
        match self { Self::Row{count,..}=>*count, Self::Shift{..}=>0, _=>1 }
    }
    fn replay(&mut self,tree:&mut Node)->Result<u64>{
        const STALE:&str="条件结构已变化，无法继续此操作。";
        match self {
            Self::MatchAll { key, value } => {
                let node = tree.find_mut(*key).filter(|n| matches!(n.kind(), "Words" | "WordList")).ok_or(STALE)?;
                let previous = node.original["requireAll"] == true;
                node.original["requireAll"] = (*value).into();
                *value = previous;
                Ok(*key)
            }
            Self::Relation { key, target, wrapper } => {
                if let Some((id, _)) = wrapper {
                    if target == "Not" {
                        let branch = tree.find(*key).ok_or(STALE)?;
                        require(tree.find(*id).is_none() && tree.node_count() < branch.domain.limits().0 &&
                            tree.level(*key).ok_or(STALE)? + branch.depth() <= branch.domain.edit_levels(),
                            "条件节点或层数已到上限，不能再包一层条件组。")?;
                    }
                }
                let node = tree.find_mut(*key).filter(|n| if literal(target) { n.domain == Domain::Name && literal(n.kind()) } else { matches!(n.kind(),"All"|"Any"|"Not") }).ok_or(STALE)?;
                let previous = node.kind().to_owned();
                if let Some((id, kind)) = wrapper {
                    if target == "Not" {
                        let mut group = make_node(*id, kind, node.domain);
                        group.children = std::mem::take(&mut node.children);
                        node.children.push(group);
                    } else {
                        require(previous == "Not" && node.children.len() == 1 &&
                            node.children[0].key == *id && node.children[0].kind() == kind.as_str(), STALE)?;
                        node.children = node.children.remove(0).children;
                    }
                } else {
                    require(target != "Not" || node.children.len() == 1, STALE)?;
                }
                node.original["type"] = target.clone().into();
                *target = previous;
                Ok(*key)
            }
            Self::Row{parent,slot,key,detached,..}=>{
                let p=tree.find_mut(*parent).filter(|p|p.group()).ok_or(STALE)?;
                if detached.is_some(){
                    require(*slot<=p.children.len(),STALE)?;
                    p.children.insert(*slot,*detached.take().unwrap());
                    Ok(*key)
                }else{
                    require(p.children.len()>1 && p.children.get(*slot).is_some_and(|n|n.key==*key),STALE)?;
                    *detached=Some(Box::new(p.children.remove(*slot)));
                    Ok(*parent)
                }
            }
            Self::Shift{key,from,to}=>{
                require(tree.position(*key)==Some(*from),STALE)?;
                let target=tree.find(to.0).filter(|n|n.group()).ok_or(STALE)?;
                require(to.1<target.children.len()+usize::from(from.0!=to.0) &&
                    tree.find(*key).is_some_and(|n|n.find(to.0).is_none()),STALE)?;
                let source=tree.find_mut(from.0).filter(|n|n.group() && n.children.len()>1).ok_or(STALE)?;
                let item=source.children.remove(from.1);
                tree.find_mut(to.0).expect("target outside moved subtree").children.insert(to.1,item);
                std::mem::swap(from,to);
                Ok(*key)
            }
            Self::Replace(other)=>{
                let n=tree.find_mut(other.key).filter(|n|n.children.is_empty()).ok_or(STALE)?;
                std::mem::swap(n,other.as_mut());
                Ok(n.key)
            }
            Self::Wrap{key,child,shell}=>{
                if shell.is_some(){
                    let n=tree.find_mut(*child).ok_or(STALE)?;
                    let old=std::mem::replace(n,*shell.take().unwrap());
                    n.children.push(old);
                    Ok(*key)
                }else{
                    let n=tree.find_mut(*key).filter(|n|n.children.len()==1 && n.children[0].key==*child).ok_or(STALE)?;
                    let old=n.children.pop().unwrap();
                    *shell=Some(Box::new(std::mem::replace(n,old)));
                    Ok(*child)
                }
            }
        }
    }
}

impl Draft {
    fn history(&self)->&History { &self.edits[usize::from(self.domain==Domain::Name)] }
    fn history_mut(&mut self)->&mut History { &mut self.edits[usize::from(self.domain==Domain::Name)] }
    fn remember(&mut self,change:Change){
        let limit=self.domain.limits().0;
        let h=self.history_mut();
        h.moving=None;
        h.redo.clear();
        while !h.undo.is_empty() && (h.undo.len()>=100 || h.undo.iter().map(Change::retained).sum::<usize>()+change.retained()>limit){
            h.undo.remove(0);
        }
        h.undo.push(change);
        self.dirty=true;
    }
    pub(super) fn remember_wrap(&mut self,key:u64,child:u64){
        self.remember(Change::Wrap{key,child,shell:None});
    }
    pub(super) fn remember_type(&mut self,old:Node){
        self.remember(Change::Replace(Box::new(old)));
    }
    pub(super) fn change_relation(&mut self, target: &str) -> Result<()> {

        let key = self.selected;
        let node = self.active().find(key).ok_or("条件不存在")?;
        let mut change = if matches!(target, "RequireAny" | "RequireAll") {
            let value = target == "RequireAll";
            require(self.domain == Domain::Body && matches!(node.kind(), "Words" | "WordList"), "请选择正文词语或词表。")?;
            if (node.original["requireAll"] == true) == value { return Ok(()); }
            Change::MatchAll { key, value }
        } else {
            let name_text = self.domain == Domain::Name && literal(node.kind()) && literal(target);
            require(name_text || matches!(node.kind(), "All" | "Any" | "Not") && matches!(target,"All"|"Any"|"Not"),
                "请选择逻辑组或普通名称条件。")?;
            if node.kind() == target { return Ok(()); }
            let wrapper = if target == "Not" && (self.domain == Domain::Name || node.children.len() > 1) {
                Some((self.next, node.kind().to_owned()))
            } else if self.domain == Domain::Name && node.kind() == "Not" {
                require(node.children.len() == 1, "不满足只能有一个子条件。")?;
                let child = &node.children[0];
                matches!(child.kind(), "Any" | "All").then(|| (child.key, child.kind().to_owned()))
            } else { None };
            Change::Relation { key, target: target.to_owned(), wrapper }
        };
        change.replay(self.active_mut())?;
        if target == "Not" && matches!(change, Change::Relation { wrapper:Some(_), .. }) { self.next += 1; }
        self.remember(change);
        Ok(())
    }

    fn removable(&self,key:u64)->bool{
        self.active().parent(key).is_some_and(|p|p.group() && p.children.len()>1)
            && self.active().find(key).is_some_and(Node::portable)
    }
    fn destination(&self,key:u64)->bool{
        let tree=self.active();
        let Some(n)=tree.find(key) else{return false};
        self.removable(key) && tree.parent(key).is_some_and(|p|p.key!=self.selected)
            && n.find(self.selected).is_none()
            && tree.find(self.selected).is_some_and(|p|p.group() && (self.domain!=Domain::Name || p.children.len()<64))
            && tree.level(self.selected).is_some_and(|depth|depth+n.depth()<=self.domain.edit_levels())
    }
    pub(super) fn move_source(&self)->Option<(String,String)> {
        let key=self.history().moving?;
        let mut numbers=Vec::new();
        let mut cursor=key;
        while let Some((parent,index))=self.active().position(cursor) {
            numbers.push((index+1).to_string());
            cursor=parent;
        }
        numbers.reverse();
        Some((key.to_string(),numbers.join(".")))
    }
    pub(super) fn operation_help(&self,enabled:&[bool;10])->Vec<slint::SharedString>{
        let tree=self.active();
        let Some(node)=tree.find(self.selected) else {return vec![];};
        let reason=|index:usize|->&str{
            if enabled[index] {return "";}
            if !self.editable {return "当前专用条件或来源为只读，原始内容保留。";}
            match index {
                0=>return "没有可移动的上一项，或相邻条件受位置保护。",
                1=>return "没有可移动的下一项，或相邻条件受位置保护。",
                5=>return "没有可撤销的结构操作。",
                6=>return "没有可重做的结构操作。",
                _=>{}
            }
            let parent=if index==2 {node} else {
                let Some(parent)=tree.parent(node.key) else {return "根条件不能复制、删除或移入其他组。";};
                if !node.portable() {return "当前条件包含受保护或不支持的类型。";}
                parent
            };
            if !parent.group() {return "此操作需要“同时满足”或“满足其中之一”条件组。";}
            if tree.level(parent.key).is_some_and(|level|level>=self.domain.edit_levels()) {return "条件层数已到上限。";}
            if matches!(index,4|7) {return "条件组至少保留一个子条件。";}
            let extra=if index==2 {1} else {node.node_count()};
            if tree.node_count()+extra>self.domain.limits().0 {return "条件节点数量已到上限。";}
            if self.domain==Domain::Name && parent.children.len()>=64 {return "名称条件组最多包含64个直接子条件。";}
            "条件层数已到上限。"
        };
        (0..8).map(|i|reason(i).into()).collect()
    }

    pub(super) fn operations(&self)->[bool;10]{
        let tree=self.active();
        let key=self.selected;
        let n=tree.find(key).expect("selected");
        let limit=self.domain.limits().0;
        let depth=self.domain.edit_levels();
        let mut enabled=[false;10];
        if !self.editable{return enabled}
        let h=self.history();
        enabled[5]=!h.undo.is_empty();
        enabled[6]=!h.redo.is_empty();
        enabled[8]=h.moving.is_some_and(|k|self.destination(k));
        enabled[9]=h.moving.is_some();
        let count=tree.node_count();
        let capacity=|p:&Node|self.domain!=Domain::Name || p.children.len()<64;
        enabled[2]=n.group() && count<limit && capacity(n) && tree.level(key).is_some_and(|l|l<depth);
        if let Some(p)=tree.parent(key).filter(|p|p.group()){
            let index=p.children.iter().position(|c|c.key==key).unwrap();
            enabled[0]=index>0 && !n.restricted() && !p.children[index-1].restricted();
            enabled[1]=index+1<p.children.len() && !n.restricted() && !p.children[index+1].restricted();
            enabled[3]=tree.level(key).is_some_and(|l|l+n.depth()-1<=depth) && capacity(p) && n.portable() && count+n.node_count()<=limit;
            enabled[4]=self.removable(key);
            enabled[7]=enabled[4];
        }
        enabled
    }
    pub(super) fn structural(&mut self,op:usize)->Result<()>{
        require(self.operations().get(op)==Some(&true),"当前条件受类型、来源、位置或容量限制，无法继续此操作。")?;
        let key=self.selected;
        let tree=self.active();
        let mut change=match op{
            0|1|8=>{
                let moving=if op==8{self.history().moving.unwrap()}else{key};
                let from=tree.position(moving).unwrap();
                let to=match op{0=>(from.0,from.1-1),1=>(from.0,from.1+1),_=>(key,tree.find(key).unwrap().children.len())};
                Change::Shift{key:moving,from,to}
            }
            2|3=>{
                let n=tree.find(key).unwrap();
                let mut next=self.next;
                let (parent,slot,item)=if op==2{
                    let item=make_node(next,self.domain.leaf(),self.domain);
                    next+=1;
                    (key,n.children.len(),item)
                }else{
                    let (parent,index)=tree.position(key).unwrap();
                    let mut item=n.clone();item.renumber(&mut next);
                    (parent,index+1,item)
                };
                self.next=next;
                Change::Row{parent,slot,key:item.key,count:item.node_count(),detached:Some(Box::new(item))}
            }
            4=>{
                let (parent,slot)=tree.position(key).unwrap();
                Change::Row{parent,slot,key,count:tree.find(key).unwrap().node_count(),detached:None}
            }
            5|6=>{
                let h=self.history_mut();
                let mut change=if op==5{h.undo.pop()}else{h.redo.pop()}.unwrap();
                let result=change.replay(self.active_mut());
                let h=self.history_mut();
                if (op==5)==result.is_ok(){h.redo.push(change)}else{h.undo.push(change)}
                let selected=result?;
                h.moving=None;
                self.select(selected);self.dirty=true;
                return Ok(())
            }
            7|9=>{self.history_mut().moving=(op==7).then_some(key);return Ok(())}
            _=>unreachable!(),
        };
        let selected=change.replay(self.active_mut())?;
        self.select(selected);
        self.remember(change);
        Ok(())
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    use serde_json::json;
    fn tree()->Draft{
        let mut d=Draft::open(json!({"id":"a","name":"采购","condition":super::super::condition("Words",vec!["甲".into()]),"matchCase":false}),true).unwrap();
        d.root=make_node(1,"All",Domain::Body);
        for k in [2,5]{
            let mut group=make_node(k,"Any",Domain::Body);
            group.children.extend([make_node(k+1,"Words",Domain::Body),make_node(k+2,"Words",Domain::Body)]);
            d.root.children.push(group);
        }
        d.next=8;
        d.select(3);
        d
    }
    #[test]
    fn relation_history_keeps_typed_text_and_group_order() {
        let mut d = tree();
        d.change_relation("RequireAll").unwrap();
        d.root.find_mut(3).unwrap().raw = "后来输入".into();
        d.structural(5).unwrap();
        assert_eq!(d.root.find(3).unwrap().raw, "后来输入");
        assert_eq!(d.root.find(3).unwrap().original["requireAll"], false);
        d.structural(6).unwrap();
        assert_eq!(d.root.find(3).unwrap().original["requireAll"], true);
        d.select(2);
        d.change_relation("Not").unwrap();
        assert_eq!(d.root.find(2).unwrap().children[0].kind(), "Any");
        d.root.find_mut(4).unwrap().raw = "第二个条件".into();
        d.structural(5).unwrap();
        assert_eq!(d.root.find(2).unwrap().kind(), "Any");
        assert_eq!(d.root.find(2).unwrap().children[1].raw, "第二个条件");
        d.structural(6).unwrap();
        assert_eq!(d.root.find(2).unwrap().children[0].children[1].key, 4);
        assert_eq!(d.root.find(4).unwrap().raw, "第二个条件");
    }
    #[test]
    fn name_relation_restores_wrapper_and_preserves_later_input() {
        let mut d = tree();
        let mut group = make_node(8,"Any",Domain::Name);
        group.children.push(make_node(9,"Contains",Domain::Name));
        d.name_root = Some(group);
        d.name_selected = Some(9);
        d.next = 10;
        d.domain(Domain::Name).unwrap();
        d.change_relation("EndsWith").unwrap();
        d.active_mut().find_mut(9).unwrap().raw = "新文字".into();
        d.structural(5).unwrap();
        assert_eq!(d.active().children[0].kind(), "Contains");
        assert_eq!(d.active().children[0].raw, "新文字");
        d.structural(6).unwrap();
        d.select(8);
        d.change_relation("Not").unwrap();
        d.change_relation("All").unwrap();
        assert_eq!(d.active().children[0].key, 9);
        d.structural(5).unwrap();
        assert_eq!(d.active().children[0].kind(), "Any");
        assert_eq!(d.active().children[0].key, 10);
        d.structural(6).unwrap();
        assert_eq!(d.active().children[0].kind(), "EndsWith");
        assert_eq!(d.next, 11);
    }
    #[test]
    fn name_negation_rejects_overflow_without_allocating_an_id() {
        let mut d = tree();
        let mut child = make_node(15, "Contains", Domain::Name);
        for id in (8..15).rev() {
            let mut parent = make_node(id, "All", Domain::Name);
            parent.children.push(child);
            child = parent;
        }
        d.name_root = Some(child);
        d.name_selected = Some(8);
        d.next = 16;
        d.domain(Domain::Name).unwrap();
        assert!(d.change_relation("Not").is_err());
        assert_eq!(d.active().depth(), 8);
        assert_eq!(d.active().kind(), "All");
        assert_eq!(d.next, 16);
        assert!(d.history().undo.is_empty());
    }
    #[test]
    fn menu_explains_only_unavailable_actions() {
        let mut d=tree();
        for key in [1,2,3,4] {
            d.select(key);
            let flags=d.operations();
            let hints=d.operation_help(&flags);
            for i in 0..8 {assert_eq!(hints[i].is_empty(),flags[i]);}
            if key==1 {assert!(hints[3].starts_with("根条件"));}
            if key==3 {assert!(hints[0].contains("上一项"));}
        }
    }
    #[test]
    fn moving_hint_stays_on_source_until_cancelled() {
        for dirty in [false,true] {
            let mut d=tree();
            d.dirty=dirty;
            let positions=|d:&Draft|(1..8).map(|k|d.root.position(k)).collect::<Vec<_>>();
            let before=positions(&d);
            d.structural(7).unwrap();
            d.select(5);
            assert_eq!(d.move_source(),Some(("3".to_owned(),"1.1".to_owned())));
            d.structural(9).unwrap();
            assert_eq!(d.move_source(),None);
            assert_eq!(d.dirty,dirty);
            assert_eq!(positions(&d),before);
            assert_eq!(d.root.node_count(),7);
            assert!(!d.operations()[5] && !d.operations()[6]);
        }
    }
    #[test]
    fn headings_follow_parent_and_one_based_path(){
        let mut d=tree();
        assert_eq!(d.root.heading(1),("".into(),"所属路径：AND · 根".into()," · 2 个条件".into()));
        assert_eq!(d.root.heading(3),("2".into(),"所属路径：AND / OR · 1.1".into(),"".into()));
        d.structural(7).unwrap();
        d.select(5);
        d.structural(8).unwrap();
        assert_eq!(d.root.heading(3),("5".into(),"所属路径：AND / OR · 2.3".into(),"".into()));
        d.structural(5).unwrap();
        assert_eq!(d.root.heading(3).1,"所属路径：AND / OR · 1.1");
        assert_eq!(d.root.heading(999),Default::default());
    }
    #[test]
    fn branch_identity_and_input_survive_replay(){
        let mut d=tree();
        d.structural(7).unwrap();
        d.select(2);
        assert!(d.structural(8).is_err());
        d.select(5);
        d.structural(8).unwrap();
        assert_eq!(d.root.position(3),Some((5,2)));
        d.root.find_mut(3).unwrap().raw="新输入😀".into();
        d.structural(5).unwrap();
        assert_eq!(d.root.position(3),Some((2,0)));
        d.structural(6).unwrap();
        assert_eq!(d.root.find(3).unwrap().raw,"新输入😀");
        d.structural(5).unwrap();
        d.structural(1).unwrap();
        assert!(d.structural(6).is_err());
        assert_eq!(d.root.position(3),Some((2,1)));
    }
    #[test]
    fn no_cycles_empty_groups_or_protected_copies(){
        let mut d=tree();
        d.select(2);d.structural(7).unwrap();
        d.select(3);
        *d.root.find_mut(3).unwrap()=make_node(3,"All",Domain::Body);
        assert!(d.structural(8).is_err());
        d.structural(9).unwrap();
        d.structural(4).unwrap();
        d.select(4);
        assert!(d.structural(4).is_err());
        d.structural(5).unwrap();
        *d.root.find_mut(4).unwrap()=make_node(4,"FileHash",Domain::Body);
        d.select(3);
        assert!(d.structural(1).is_err());
        d.select(2);
        assert!(d.structural(3).is_err());
    }
    #[test]
    fn copy_allocates_fresh_keys_and_detaches_without_losing_edits(){
        let mut d=tree();
        d.select(2);d.structural(3).unwrap();
        assert_eq!(d.root.position(8),Some((1,1)));
        assert_eq!(d.root.position(9),Some((8,0)));
        d.root.find_mut(9).unwrap().raw="copied".into();
        d.structural(5).unwrap();
        assert!(d.root.find(8).is_none());
        d.structural(6).unwrap();
        assert_eq!(d.root.find(9).unwrap().raw,"copied");
        assert_ne!(d.root.find(3).unwrap().raw,"copied");
    }
    #[test]
    fn body_edit_depth_counts_the_root_as_zero(){
        let mut d=tree();
        let mut target=5;
        for k in 8..=14{
            d.root.find_mut(target).unwrap().children.push(make_node(k,"All",Domain::Body));
            target=k;
        }
        d.structural(7).unwrap();
        d.select(14);
        assert!(!d.operations()[2] && !d.operations()[8]);
        d.select(13);
        assert!(d.operations()[2] && d.operations()[8]);
        d.structural(8).unwrap();
        assert_eq!(d.root.level(3),Some(9));
    }
    #[test]
    fn history_is_bounded_and_separate_per_domain(){
        let mut d=tree();
        for _ in 0..51{d.structural(1).unwrap();d.structural(0).unwrap();}
        assert_eq!(d.history().undo.len(),100);
        d.name_root=Some(make_node(8,"All",Domain::Name));d.name_selected=Some(8);d.next=9;
        d.domain(Domain::Name).unwrap();
        assert!(d.structural(5).is_err());
        for _ in 0..64{d.select(8);d.structural(2).unwrap();}
        assert!(d.structural(3).is_err());
        d.select(8);assert!(d.structural(2).is_err());
        d.domain(Domain::Body).unwrap();
        d.structural(5).unwrap();
        assert_eq!(d.root.position(3),Some((2,1)));
    }
}
